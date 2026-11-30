using System.DirectoryServices.AccountManagement;
using System.DirectoryServices;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Autoprint.Server.Data;
using Autoprint.Server.Helpers;
using Autoprint.Server.Models.Security;
using Autoprint.Shared.DTOs;
using Autoprint.Shared.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace Autoprint.Server.Services
{
    public interface IAuthService
    {
        Task<LoginResponse?> LoginAsync(LoginRequest request);
        Task<bool> IsDirectoryLoginAsync(string username);
        Task<LoginResponse?> RefreshAsync(int userId, long authTime);
        Task<List<AdSearchResultDto>> SearchAdAsync(string query, AdMappingType type, bool applyLoginFilter = true);
    }

    /// <summary>L'annuaire n'a pas pu être interrogé pendant la connexion d'un utilisateur AD.</summary>
    public class DirectoryUnavailableException : Exception
    {
        public DirectoryUnavailableException(Exception inner)
            : base("Annuaire Active Directory injoignable : vos droits ne peuvent pas être vérifiés. Réessayez dans quelques minutes.", inner) { }

        protected DirectoryUnavailableException(string message, Exception? inner) : base(message, inner) { }
    }

    public class AuthService : IAuthService
    {
        private readonly ApplicationDbContext _context;
        private readonly IConfiguration _configuration;
        private readonly SecretProtector _secrets;

        public AuthService(ApplicationDbContext context, IConfiguration configuration, SecretProtector secrets)
        {
            _context = context;
            _configuration = configuration;
            _secrets = secrets;
        }

        /// <summary>
        /// Vrai si la connexion de cet identifiant est vérifiée par l'annuaire (pas de compte local Autoprint) :
        /// ses échecs comptent aussi dans le seuil de verrouillage du domaine (B53).
        /// </summary>
        public async Task<bool> IsDirectoryLoginAsync(string username) =>
            !await _context.Users.AnyAsync(u => u.Username == username && !u.IsAdUser);

        public async Task<LoginResponse?> LoginAsync(LoginRequest request)
        {
            User? user = null;

            var localUser = await _context.Users
                .AsSplitQuery()
                .Include(u => u.UserRoles).ThenInclude(ur => ur.Role).ThenInclude(r => r.RolePermissions).ThenInclude(rp => rp.Permission)
                .FirstOrDefaultAsync(u => u.Username == request.Username);

            if (localUser != null && !localUser.IsAdUser)
            {
                if (SecurityHelper.VerifyPassword(localUser.PasswordHash ?? "", request.Password))
                {
                    user = localUser;

                    if (SecurityHelper.IsRehashNeeded(localUser.PasswordHash ?? ""))
                    {
                        // Ancien hachage SHA-256 non salé : on migre, et on impose un nouveau mot de passe
                        // (l'ancien a pu être exposé sous une forme facilement cassable)
                        localUser.PasswordHash = SecurityHelper.HashPassword(request.Password);
                        localUser.ForceChangePassword = true;
                    }
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                var settings = await _context.ServerSettings
                    .Where(s => s.Key == "AdDomain" || s.Key == "AdServiceUser" || s.Key == "AdServicePassword")
                    .ToListAsync();

                string domain = settings.FirstOrDefault(s => s.Key == "AdDomain")?.Value ?? _configuration["Ldap:Domain"] ?? "";
                string serviceUser = settings.FirstOrDefault(s => s.Key == "AdServiceUser")?.Value ?? "";
                string servicePass = _secrets.Unprotect(settings.FirstOrDefault(s => s.Key == "AdServicePassword")?.Value);

                if (!string.IsNullOrWhiteSpace(domain) && !string.IsNullOrWhiteSpace(serviceUser) && !string.IsNullOrWhiteSpace(servicePass))
                {
                    bool isAuthenticated = false;
                    string effectiveLogin = request.Username;

                    // Compte de service refusé il y a moins de 5 min, même mot de passe : on ne le présente plus à l'annuaire
                    AdServiceAccount.ThrowIfPaused(servicePass);

                    try
                    {
                        if (request.Username.Contains("@"))
                        {
                            string ldapPath = $"LDAP://{domain}";
                            using var searchEntry = new System.DirectoryServices.DirectoryEntry(ldapPath, serviceUser, servicePass, AuthenticationTypes.Secure);
                            using var searcher = new System.DirectoryServices.DirectorySearcher(searchEntry);

                            searcher.Filter = $"(&(objectClass=user){AddressFilter(request.Username)})";
                            searcher.PropertiesToLoad.Add("sAMAccountName");

                            var result = searcher.FindOne();
                            if (result != null && result.Properties["sAMAccountName"].Count > 0)
                            {
                                effectiveLogin = result.Properties["sAMAccountName"][0].ToString()!;
                                Console.WriteLine($"[AUTH] Email '{request.Username}' résolu en Login '{effectiveLogin}'");
                            }
                        }

                        string effectiveServiceUser = serviceUser;
                        if (!serviceUser.Contains("\\") && !serviceUser.Contains("@"))
                        {
                            effectiveServiceUser = $"{serviceUser}@{domain}";
                        }

                        var options = ContextOptions.Negotiate | ContextOptions.Sealing;
                        using var context = new PrincipalContext(ContextType.Domain, domain, null, options, effectiveServiceUser, servicePass);

                        if (context.ValidateCredentials(effectiveLogin, request.Password, options))
                        {
                            isAuthenticated = true;
                        }
                        else if (!effectiveLogin.Contains("\\") && !effectiveLogin.Contains("@"))
                        {
                            if (context.ValidateCredentials($"{domain}\\{effectiveLogin}", request.Password))
                            {
                                isAuthenticated = true;
                            }
                        }
                    }
                    catch (Exception ex) when (IsDirectoryUnreachable(ex))
                    {
                        // Contrôleur de domaine injoignable : ce n'est pas un mauvais mot de passe. Avant : « Identifiants incorrects »
                        // et un échec compté (blocage du compte après 3 essais pendant une panne réseau) (B68)
                        Console.WriteLine($"[AuthService] Annuaire injoignable : {ex.Message}");
                        throw new DirectoryUnavailableException(ex);
                    }
                    catch (Exception ex)
                    {
                        // Refus du compte de service (et non de l'utilisateur) : message explicite, pause, échec non compté
                        AdServiceAccount.ThrowIfRejected(ex, servicePass);
                        Console.WriteLine($"[AuthService] Erreur Login AD : {ex.Message}");
                    }

                    if (isAuthenticated)
                    {
                        user = await SyncAdUserAsync(effectiveLogin);
                    }
                }
            }

            if (user == null || !user.IsActive) return null;

            bool passwordExpired = false;
            if (!user.IsAdUser)
            {
                if (user.ForceChangePassword) passwordExpired = true;
                else
                {
                    int maxDays = 90;
                    var setting = await _context.ServerSettings.FirstOrDefaultAsync(s => s.Key == "PasswordExpirationDays");
                    if (setting != null && int.TryParse(setting.Value, out int days)) maxDays = days;
                    if (maxDays > 0)
                    {
                        if (user.LastPasswordChangeDate == null) passwordExpired = true;
                        else if (DateTime.UtcNow > user.LastPasswordChangeDate.Value.AddDays(maxDays)) passwordExpired = true;
                    }
                }
            }

            var permissions = await GetUserPermissionsAsync(user);

            if (!permissions.Any() && !user.UserRoles.Any())
            {
                Console.WriteLine($"[AUTH] {user.Username} : Auth OK mais aucun rôle.");
                throw new UnauthorizedAccessException("NO_ACCESS");
            }

            user.LastLogin = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            var token = GenerateJwtToken(user, permissions, passwordExpired, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            return new LoginResponse
            {
                Token = token,
                Username = user.Username,
                DisplayName = user.DisplayName,
                Permissions = permissions,
                PasswordExpired = passwordExpired,
                IdleTimeoutMinutes = await GetIdleTimeoutMinutesAsync()
            };
        }

        /// <summary>
        /// Compte correspondant à une adresse saisie à la connexion : attribut mail, nom de connexion principal (UPN), ou
        /// adresses Exchange / Microsoft 365 (proxyAddresses, « SMTP:adresse » ; la comparaison ignore la casse du préfixe).
        /// Partagé avec le test « Vérifier un compte » des paramètres.
        /// </summary>
        /// <summary>Identifiant saisi sans les caractères invisibles (espace insécable, marques de mise en forme copiées).</summary>
        public static string CleanLogin(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var sb = new System.Text.StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (c is '\u00A0' or '\u202F' or '\u2007') { sb.Append(' '); continue; }
                if (c is >= '\u200B' and <= '\u200F' || c is >= '\u202A' and <= '\u202E' || c is '\u2060' or '\uFEFF' || char.IsControl(c)) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public static string AddressFilter(string address)
        {
            string safe = SecurityHelper.EscapeLdapFilter(CleanLogin(address));
            return $"(|(mail={safe})(userPrincipalName={safe})(proxyAddresses=smtp:{safe}))";
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        /// <param name="applyLoginFilter">Faux pour chercher un groupe à mettre dans le filtre de connexion (Paramètres) : le filtre
        /// des comptes autorisés (souvent memberOf=…) ne doit pas s'appliquer aux groupes eux-mêmes.</param>
        public async Task<List<AdSearchResultDto>> SearchAdAsync(string query, AdMappingType type, bool applyLoginFilter = true)
        {
            if (!OperatingSystem.IsWindows()) return new List<AdSearchResultDto>();

            var settings = await _context.ServerSettings.ToListAsync();

            string domain = settings.FirstOrDefault(s => s.Key == "AdDomain")?.Value ?? "";
            string baseDn = settings.FirstOrDefault(s => s.Key == "AdBaseDn")?.Value ?? "";
            string customFilter = settings.FirstOrDefault(s => s.Key == "AdLdapFilter")?.Value ?? "";
            string serviceUser = settings.FirstOrDefault(s => s.Key == "AdServiceUser")?.Value ?? "";
            string servicePass = _secrets.Unprotect(settings.FirstOrDefault(s => s.Key == "AdServicePassword")?.Value);

            if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(serviceUser) || string.IsNullOrWhiteSpace(servicePass))
            {
                Console.WriteLine("[AuthService] Configuration AD incomplète (Compte de service manquant).");
                return new List<AdSearchResultDto>();
            }

            AdServiceAccount.ThrowIfPaused(servicePass);

            return await Task.Run(() =>
            {
                var results = new List<AdSearchResultDto>();
                try
                {
                    string ldapPath = string.IsNullOrEmpty(baseDn) ? $"LDAP://{domain}" : $"LDAP://{domain}/{baseDn}";

                    using var entry = new System.DirectoryServices.DirectoryEntry(
                        ldapPath,
                        serviceUser,
                        servicePass,
                        System.DirectoryServices.AuthenticationTypes.Secure
                    );

                    using var searcher = new System.DirectoryServices.DirectorySearcher(entry);

                    string safeQuery = SecurityHelper.EscapeLdapFilter(query);
                    string classFilter = (type == AdMappingType.Group) ? "(objectClass=group)" : "(objectClass=user)";
                    string queryFilter = $"(|(sAMAccountName=*{safeQuery}*)(name=*{safeQuery}*))";
                    string globalFilter = !applyLoginFilter || string.IsNullOrWhiteSpace(customFilter) ? "" : customFilter;

                    searcher.Filter = $"(&{classFilter}{queryFilter}{globalFilter})";
                    searcher.SizeLimit = 20;

                    foreach (System.DirectoryServices.SearchResult res in searcher.FindAll())
                    {
                        string name = res.Properties["name"].Count > 0 ? res.Properties["name"][0].ToString()! : "Inconnu";
                        string sam = res.Properties["sAMAccountName"].Count > 0 ? res.Properties["sAMAccountName"][0].ToString()! : "";
                        string desc = res.Properties["description"].Count > 0 ? res.Properties["description"][0].ToString()! : "";
                        string dn = res.Properties["distinguishedName"].Count > 0 ? res.Properties["distinguishedName"][0].ToString()! : "";

                        if (!string.IsNullOrEmpty(sam))
                        {
                            results.Add(new AdSearchResultDto { Name = name, SamAccountName = sam, Description = desc, Type = type, DistinguishedName = dn,
                                MemberOfFilter = string.IsNullOrEmpty(dn) ? null : $"(memberOf={SecurityHelper.EscapeLdapFilter(dn)})" });
                        }
                    }
                }
                catch (Exception ex)
                {
                    AdServiceAccount.ThrowIfRejected(ex, servicePass);
                    Console.WriteLine($"Erreur Recherche AD: {ex.Message}");
                }
                return results;
            });
        }

        private async Task<User> SyncAdUserAsync(string username)
        {
            string cleanUsername = username.Contains("\\") ? username.Split('\\')[1] : username;
            string adDisplayName = cleanUsername;
            string? adEmail = null;

            if (OperatingSystem.IsWindows())
            {
                var settings = await _context.ServerSettings.ToListAsync();
                string domain = settings.FirstOrDefault(s => s.Key == "AdDomain")?.Value ?? _configuration["Ldap:Domain"] ?? "";
                string baseDn = settings.FirstOrDefault(s => s.Key == "AdBaseDn")?.Value ?? "";
                string serviceUser = settings.FirstOrDefault(s => s.Key == "AdServiceUser")?.Value ?? "";
                string servicePass = _secrets.Unprotect(settings.FirstOrDefault(s => s.Key == "AdServicePassword")?.Value);
                try
                {
                    if (!string.IsNullOrEmpty(domain) && !string.IsNullOrEmpty(serviceUser) && !string.IsNullOrEmpty(servicePass))
                    {
                        string ldapPath = string.IsNullOrEmpty(baseDn) ? $"LDAP://{domain}" : $"LDAP://{domain}/{baseDn}";

                        using DirectoryEntry entry = new DirectoryEntry(
                            ldapPath,
                            serviceUser,
                            servicePass,
                            AuthenticationTypes.Secure
                        );

                        using DirectorySearcher searcher = new DirectorySearcher(entry);
                        string safeCleanUsername = SecurityHelper.EscapeLdapFilter(cleanUsername);
                        searcher.Filter = $"(&(objectClass=user)(sAMAccountName={safeCleanUsername}))";
                        searcher.PropertiesToLoad.Add("displayName");
                        searcher.PropertiesToLoad.Add("mail");
                        searcher.PropertiesToLoad.Add("givenName");
                        searcher.PropertiesToLoad.Add("sn");

                        SearchResult? result = searcher.FindOne();

                        if (result != null)
                        {
                            string firstName = result.Properties["givenName"].Count > 0 ? result.Properties["givenName"][0].ToString()! : "";
                            string lastName = result.Properties["sn"].Count > 0 ? result.Properties["sn"][0].ToString()! : "";
                            string rawDisplayName = result.Properties["displayName"].Count > 0 ? result.Properties["displayName"][0].ToString()! : "";

                            if (!string.IsNullOrEmpty(firstName) && !string.IsNullOrEmpty(lastName))
                                adDisplayName = $"{firstName} {lastName.ToUpper()}";
                            else if (!string.IsNullOrEmpty(rawDisplayName))
                                adDisplayName = rawDisplayName;

                            if (result.Properties["mail"].Count > 0)
                                adEmail = result.Properties["mail"][0].ToString();
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Avant : ignoré, puis une deuxième liaison refusée pour les groupes (verrouillage plus rapide du compte)
                    AdServiceAccount.ThrowIfRejected(ex, servicePass);
                    Console.WriteLine($"[SyncService] Erreur Sync AD: {ex.Message}");
                }
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Username == cleanUsername);

            if (user == null)
            {
                user = new User { Username = cleanUsername, DisplayName = adDisplayName, Email = adEmail, IsAdUser = true, IsActive = true, LastLogin = DateTime.UtcNow };
                _context.Users.Add(user);
            }
            else
            {
                user.DisplayName = adDisplayName;
                user.Email = adEmail;
                user.IsAdUser = true;
                user.LastLogin = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();

            if (OperatingSystem.IsWindows()) await ApplyAdGroupMappings(user);

            return user;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private async Task ApplyAdGroupMappings(User user)
        {
            var settings = await _context.ServerSettings.ToListAsync();
            string domain = settings.FirstOrDefault(s => s.Key == "AdDomain")?.Value ?? _configuration["Ldap:Domain"] ?? "";
            string baseDn = settings.FirstOrDefault(s => s.Key == "AdBaseDn")?.Value ?? "";
            string serviceUser = settings.FirstOrDefault(s => s.Key == "AdServiceUser")?.Value ?? "";
            string servicePass = _secrets.Unprotect(settings.FirstOrDefault(s => s.Key == "AdServicePassword")?.Value);
            try
            {
                if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(serviceUser)) return;

                string ldapPath = string.IsNullOrEmpty(baseDn) ? $"LDAP://{domain}" : $"LDAP://{domain}/{baseDn}";

                using DirectoryEntry entry = new DirectoryEntry(
                    ldapPath,
                    serviceUser,
                    servicePass,
                    AuthenticationTypes.Secure
                );

                using DirectorySearcher searcher = new DirectorySearcher(entry);
                string safeUsername = SecurityHelper.EscapeLdapFilter(user.Username);
                searcher.Filter = $"(&(objectClass=user)(sAMAccountName={safeUsername}))";
                searcher.PropertiesToLoad.Add("distinguishedName");

                SearchResult? userResult = searcher.FindOne();

                // Compte hors de la base de recherche (Base DN) : aucun groupe vérifiable, les rôles AD de groupe sont retirés.
                // Les groupes sont cherchés dans la Base DN (choix voulu, pour cibler une grande forêt) : elle doit couvrir
                // les utilisateurs ET leurs groupes.
                // Identifiant (sAMAccountName) et nom (name) de chaque groupe : une association peut porter l'un ou l'autre
                // (avant le 25/11/2026, la console enregistrait le nom, alors que seul l'identifiant était comparé : rôle jamais
                // attribué dès que les deux diffèrent, ex. « Support Informatique » / « GG_Support »).
                var adGroupNames = new List<string>();
                if (userResult != null)
                {
                    string userDn = userResult.Properties["distinguishedName"][0].ToString()!;

                    using DirectorySearcher groupSearcher = new DirectorySearcher(entry);
                    groupSearcher.Filter = $"(&(objectClass=group)(member:1.2.840.113556.1.4.1941:={SecurityHelper.EscapeLdapFilter(userDn)}))";
                    groupSearcher.PropertiesToLoad.Add("sAMAccountName");
                    groupSearcher.PropertiesToLoad.Add("name");
                    groupSearcher.PageSize = 1000;

                    foreach (SearchResult groupRes in groupSearcher.FindAll())
                    {
                        foreach (var prop in new[] { "sAMAccountName", "name" })
                            if (groupRes.Properties[prop].Count > 0) adGroupNames.Add(groupRes.Properties[prop][0].ToString()!);
                    }
                }

                {
                    var allMappings = await _context.AdRoleMappings.ToListAsync();
                    var applicableMappings = new List<AdRoleMapping>();

                    foreach (var mapping in allMappings)
                    {
                        bool match = false;

                        if (mapping.MappingType == AdMappingType.Group)
                        {
                            if (adGroupNames.Any(g => g.Equals(mapping.AdIdentifier, StringComparison.OrdinalIgnoreCase))) match = true;
                        }
                        else if (mapping.MappingType == AdMappingType.User)
                        {
                            if (mapping.AdIdentifier.Equals(user.Username, StringComparison.OrdinalIgnoreCase)) match = true;
                        }

                        if (match) applicableMappings.Add(mapping);
                    }

                    // Les rôles issus de l'AD sont recalculés à chaque connexion (retrait du groupe = retrait du rôle).
                    // Les rôles attribués manuellement (IsFromAd = false) sont conservés.
                    var currentRoles = await _context.UserRoles.Where(ur => ur.UserId == user.Id).ToListAsync();
                    var targetAdRoleIds = applicableMappings.Select(m => m.RoleId).Distinct().ToHashSet();

                    var rolesToRemove = currentRoles.Where(ur => ur.IsFromAd && !targetAdRoleIds.Contains(ur.RoleId)).ToList();
                    var rolesToAdd = targetAdRoleIds.Where(id => !currentRoles.Any(ur => ur.RoleId == id)).ToList();

                    _context.UserRoles.RemoveRange(rolesToRemove);
                    foreach (var roleId in rolesToAdd)
                    {
                        _context.UserRoles.Add(new UserRole { UserId = user.Id, RoleId = roleId, IsFromAd = true });
                    }

                    // Les autres sessions ouvertes de cet utilisateur portent d'anciens droits : on les coupe
                    if (rolesToRemove.Count > 0 || rolesToAdd.Count > 0) user.RenewSecurityStamp();

                    await _context.SaveChangesAsync();
                }
            }
            catch (System.Runtime.InteropServices.COMException ex) // inclut DirectoryServicesCOMException (serveur LDAP injoignable, délai dépassé…)
            {
                // Annuaire injoignable : impossible de vérifier les groupes, donc de savoir si des droits ont été retirés.
                // La connexion est refusée plutôt que d'accorder des rôles peut-être révoqués (backlog B13).
                // Compte de service refusé : message explicite au lieu de « annuaire injoignable », et pause (anti-verrouillage).
                AdServiceAccount.ThrowIfRejected(ex, servicePass);
                Console.WriteLine($"[AD-SYNC-ERROR] {ex.Message}");
                throw new DirectoryUnavailableException(ex);
            }
        }

        // Serveur d'annuaire injoignable (et non refus des identifiants) : PrincipalServerDownException, LDAP 81 / 0x8007203A…
        private static bool IsDirectoryUnreachable(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is PrincipalServerDownException) return true;
                if (e is System.DirectoryServices.Protocols.LdapException ldap && ldap.ErrorCode is 81 or 85 or 91) return true;
                if (e is System.Runtime.InteropServices.COMException com && (uint)com.HResult is 0x8007203A or 0x80072030 or 0x8007054B) return true;
            }
            return false;
        }

        private async Task<List<string>> GetUserPermissionsAsync(User user)
        {
            var permissions = await _context.UserRoles
                .Where(ur => ur.UserId == user.Id)
                .SelectMany(ur => ur.Role.RolePermissions)
                .Select(rp => rp.Permission.Code)
                .Distinct()
                .ToListAsync();

            // « Administration » donne tous les droits, y compris ceux ajoutés par une mise à jour
            if (permissions.Contains(PermissionGuard.AdminPermission))
                permissions = await _context.Permissions.Select(p => p.Code).ToListAsync();

            return permissions;
        }

        // Durée maximale d'une session, renouvellements compris : au-delà, reconnexion obligatoire (backlog B19)
        private static readonly TimeSpan MaxSessionLifetime = TimeSpan.FromHours(10);

        /// <summary>
        /// Renouvellement silencieux du jeton par la console (backlog B19) : droits et statut relus en base,
        /// date de connexion d'origine conservée pour appliquer la durée maximale de session.
        /// </summary>
        public async Task<LoginResponse?> RefreshAsync(int userId, long authTime)
        {
            if (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(authTime) > MaxSessionLifetime) return null;

            var user = await _context.Users
                .Include(u => u.UserRoles)
                .FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null || !user.IsActive) return null;

            var permissions = await GetUserPermissionsAsync(user);
            if (!permissions.Any()) return null;

            bool passwordExpired = !user.IsAdUser && (user.ForceChangePassword || await IsPasswordExpiredAsync(user));
            return new LoginResponse
            {
                Token = GenerateJwtToken(user, permissions, passwordExpired, authTime),
                Username = user.Username,
                DisplayName = user.DisplayName,
                Permissions = permissions,
                PasswordExpired = passwordExpired,
                IdleTimeoutMinutes = await GetIdleTimeoutMinutesAsync()
            };
        }

        // Déconnexion de la console après inactivité (B35) : réglage « Security_IdleTimeoutMinutes », 30 minutes par défaut, 0 = jamais
        private async Task<int> GetIdleTimeoutMinutesAsync()
        {
            var value = (await _context.ServerSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == "Security_IdleTimeoutMinutes"))?.Value;
            return int.TryParse(value, out int minutes) && minutes >= 0 ? Math.Min(minutes, 1440) : 30;
        }

        private async Task<bool> IsPasswordExpiredAsync(User user)
        {
            int maxDays = 90;
            var setting = await _context.ServerSettings.FirstOrDefaultAsync(s => s.Key == "PasswordExpirationDays");
            if (setting != null && int.TryParse(setting.Value, out int days)) maxDays = days;
            if (maxDays <= 0) return false;
            return user.LastPasswordChangeDate == null || DateTime.UtcNow > user.LastPasswordChangeDate.Value.AddDays(maxDays);
        }

        private string GenerateJwtToken(User user, List<string> permissions, bool passwordExpired, long authTime)
        {
            var key = Encoding.ASCII.GetBytes(_configuration["Jwt:Key"]!);
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.Username),
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("DisplayName", user.DisplayName ?? ""),
                // Vérifiée à chaque requête (Program.cs, OnTokenValidated) pour pouvoir révoquer les sessions
                new Claim("sstamp", user.SecurityStamp ?? ""),
                // Date de la connexion d'origine (conservée lors des renouvellements)
                new Claim("auth_time", authTime.ToString(), ClaimValueTypes.Integer64)
            };

            if (passwordExpired) claims.Add(new Claim("ForcePasswordChange", "true"));
            foreach (var perm in permissions) claims.Add(new Claim("Permission", perm));

            double expireMinutes = double.Parse(_configuration["Jwt:ExpireMinutes"] ?? "60");

            var tokenDescriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Expires = DateTime.UtcNow.AddMinutes(expireMinutes),
                SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature),
                Issuer = _configuration["Jwt:Issuer"],
                Audience = _configuration["Jwt:Audience"]
            };
            var tokenHandler = new JwtSecurityTokenHandler();
            return tokenHandler.WriteToken(tokenHandler.CreateToken(tokenDescriptor));
        }
    }
}