using Autoprint.Server.Data;
using Autoprint.Server.Helpers;
using Autoprint.Server.Services;
using Autoprint.Shared;
using Autoprint.Shared.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;

namespace Autoprint.Server.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class SettingsController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IEmailService _emailService;
        private readonly AuditService _auditService;
        private readonly SecretProtector _secrets;

        public SettingsController(ApplicationDbContext context, IEmailService emailService, AuditService auditService, SecretProtector secrets)
        {
            _context = context;
            _emailService = emailService;
            _auditService = auditService;
            _secrets = secrets;
        }

        [HttpGet]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<ActionResult<IEnumerable<ServerSetting>>> GetSettings()
        {
            var settings = await _context.ServerSettings.AsNoTracking().ToListAsync();
            foreach (var s in settings)
            {
                // Liste unique des secrets (SecretProtector) : tout nouveau secret est masqué automatiquement
                if (SecretProtector.IsSecret(s.Key) && !string.IsNullOrEmpty(s.Value))
                {
                    s.Value = "●●●●●●●●";
                }
            }

            return settings;
        }

        // Lecture de la clé agent en clair, à la demande et tracée dans l'audit (la liste des paramètres la masque)
        [HttpGet("agent-key")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<IActionResult> RevealAgentKey()
        {
            var key = _secrets.Unprotect(await _context.ServerSettings.Where(s => s.Key == "AgentApiKey").Select(s => s.Value).FirstOrDefaultAsync());
            if (string.IsNullOrEmpty(key)) return NotFound("Clé agent absente.");

            _auditService.LogAction("AGENT_KEY_REVEAL", "Consultation de la clé d'API agent", User.Identity?.Name, "WARNING", resourceName: "AgentApiKey");
            await _context.SaveChangesAsync();

            return Ok(new { key });
        }

        public class AgentKeyRotationDto
        {
            public int TransitionDays { get; set; } = 30;
            /// <summary>Confirme une rotation alors qu'une transition est en cours (la clé d'origine est alors refusée tout de suite).</summary>
            public bool Force { get; set; }
        }

        // Nouvelle clé agent (backlog B18). L'ancienne reste acceptée pendant la période de transition (0 à 90 jours),
        // le temps de redéployer la nouvelle clé sur les postes (MSI APIKEY=..., GPO, registre HKLM\SOFTWARE\Autoprint).
        [HttpPost("agent-key/rotate")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<IActionResult> RotateAgentKey([FromBody] AgentKeyRotationDto dto)
        {
            if (dto.TransitionDays is < 0 or > 90) return BadRequest("Période de transition : de 0 à 90 jours.");

            var current = await _context.ServerSettings.FindAsync("AgentApiKey");
            if (current == null) return NotFound("Clé agent absente.");

            // Sécurité (recette du 12/11, double clic) : une seule « ancienne » clé est gardée ; une nouvelle rotation pendant
            // une transition refuserait aussitôt la clé d'origine, encore utilisée par les postes non mis à jour
            var previousUntil = await _context.ServerSettings.FindAsync("AgentApiKeyPreviousExpiresAt");
            if (!dto.Force && DateTime.TryParse(previousUntil?.Value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var until) && until > DateTime.UtcNow)
                return Conflict(new { message = $"Une transition de clé est déjà en cours (jusqu'au {until.ToLocalTime():dd/MM/yyyy HH:mm}). Une nouvelle clé refuserait immédiatement la clé d'origine : confirmez explicitement pour forcer." , transitionUntil = until });

            var newKey = Guid.NewGuid().ToString();
            if (dto.TransitionDays > 0)
            {
                await UpsertSetting("AgentApiKeyPrevious", current.Value, "PASSWORD", "Ancienne clé API agent (période de transition)");
                await UpsertSetting("AgentApiKeyPreviousExpiresAt", DateTime.UtcNow.AddDays(dto.TransitionDays).ToString("o"), "STRING", "Fin de validité de l'ancienne clé agent");
            }
            else
            {
                await UpsertSetting("AgentApiKeyPrevious", "", "PASSWORD", "Ancienne clé API agent (période de transition)");
                await UpsertSetting("AgentApiKeyPreviousExpiresAt", "", "STRING", "Fin de validité de l'ancienne clé agent");
            }
            current.Value = _secrets.Protect(newKey);

            _auditService.LogAction("AGENT_KEY_ROTATE",
                dto.TransitionDays > 0 ? $"Nouvelle clé API agent (ancienne clé acceptée encore {dto.TransitionDays} jour(s))" : "Nouvelle clé API agent (ancienne clé révoquée immédiatement)",
                User.Identity?.Name, "WARNING", resourceName: "AgentApiKey");
            await _context.SaveChangesAsync();

            return Ok(new { key = newKey, previousValidUntil = dto.TransitionDays > 0 ? DateTime.UtcNow.AddDays(dto.TransitionDays) : (DateTime?)null });
        }

        // ---------- Noms d'hôte acceptés (B82) ----------

        public class AllowedHostsDto
        {
            public List<string> Hosts { get; set; } = new();
            /// <summary>Nom par lequel la console est ouverte (ne peut pas être retiré).</summary>
            public string? CurrentHost { get; set; }
        }

        [HttpGet("allowed-hosts")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public ActionResult<AllowedHostsDto> GetAllowedHosts([FromServices] AllowedHostsService hosts)
            => new AllowedHostsDto { Hosts = hosts.Hosts.ToList(), CurrentHost = Request.Host.Host };

        // Remplace la liste. Garde-fous : au moins un nom, noms valides, le nom de la console ouverte reste dans la liste
        [HttpPut("allowed-hosts")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<IActionResult> SaveAllowedHosts([FromBody] AllowedHostsDto dto, [FromServices] AllowedHostsService hosts)
        {
            var list = AllowedHostsService.Parse(string.Join(";", dto.Hosts ?? new()));
            if (list.Count == 0) return BadRequest("Indiquez au moins un nom (le nom public de la console).");
            var invalid = list.FirstOrDefault(h => !AllowedHostsService.IsValidHost(h));
            if (invalid != null) return BadRequest($"Nom invalide : « {invalid} » (ex : autoprint.mondomaine.fr, sans https:// ni port).");

            string current = Request.Host.Host;
            if (!AllowedHostsService.IsLocal(current) && !list.Any(h => h.Equals(current, StringComparison.OrdinalIgnoreCase)))
                return BadRequest($"Le nom « {current} », par lequel vous êtes connecté, ne peut pas être retiré : ouvrez la console avec un autre nom de la liste pour le retirer.");

            var before = string.Join(";", hosts.Hosts);
            await hosts.SaveAsync(_context, list);
            _auditService.LogAction("ALLOWED_HOSTS_UPDATE", $"Noms d'hôte acceptés : {before} → {string.Join(";", list)}", User.Identity?.Name, "WARNING", resourceName: AllowedHostsService.SettingKey);
            await _context.SaveChangesAsync();

            return Ok(new AllowedHostsDto { Hosts = list, CurrentHost = current });
        }

        // Valeur déjà chiffrée (ou non secrète) : écrite telle quelle
        private async Task UpsertSetting(string key, string value, string type, string description)
        {
            var setting = await _context.ServerSettings.FindAsync(key);
            if (setting == null) _context.ServerSettings.Add(new ServerSetting { Key = key, Value = value, Type = type, Description = description });
            else setting.Value = value;
        }

        [HttpPost("Save")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<IActionResult> SaveSettings([FromBody] SettingsUpdateDto dto)
        {
            if (!string.IsNullOrWhiteSpace(dto.AdLdapFilter) && LdapFilterNormalizer.Normalize(dto.AdLdapFilter) == null)
                return BadRequest(LdapFilterError);

            // Campagne SNMP : une adresse d'expéditeur vide était acceptée, puis chaque envoi (rapports, alertes,
            // mot de passe oublié) échouait avec « The value cannot be an empty string (address) »
            if (!string.IsNullOrWhiteSpace(dto.SmtpHost) && !System.Net.Mail.MailAddress.TryCreate(dto.SmtpFromAddress.Trim(), out _))
                return BadRequest("Adresse de l'expéditeur invalide : indiquez une adresse e-mail (ex. autoprint@mondomaine.fr).");

            var currentSettings = await _context.ServerSettings.ToDictionaryAsync(s => s.Key, s => s.Value);

            // Compte de service AD (25/11/2026) : un mot de passe faux était enregistré sans contrôle, puis chaque connexion AD
            // le présentait à l'annuaire jusqu'à verrouiller le compte. Il est maintenant essayé une fois avant l'enregistrement.
            bool adPasswordTyped = !IsEmptyOrMasked(dto.AdServicePassword);
            bool adAccountChanged = adPasswordTyped
                || !string.Equals(currentSettings.GetValueOrDefault("AdServiceUser") ?? "", dto.AdServiceUser, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(currentSettings.GetValueOrDefault("AdDomain") ?? "", dto.AdDomain, StringComparison.OrdinalIgnoreCase);
            // Le compte de service sert dès qu'un identifiant est renseigné (comme la connexion et la recherche AD) ;
            // l'ancien interrupteur « AdUseServiceAccount » n'est plus affiché dans la console
            dto.AdUseServiceAccount = !string.IsNullOrWhiteSpace(dto.AdServiceUser);
            if (OperatingSystem.IsWindows() && dto.AdUseServiceAccount && adAccountChanged
                && !string.IsNullOrWhiteSpace(dto.AdDomain) && !string.IsNullOrWhiteSpace(dto.AdServiceUser))
            {
                string pass = adPasswordTyped ? dto.AdServicePassword : _secrets.Unprotect(currentSettings.GetValueOrDefault("AdServicePassword"));
                if (!string.IsNullOrEmpty(pass))
                {
                    string? refus = CheckServiceAccount(dto.AdDomain, dto.AdServiceUser, pass);
                    if (refus != null) return BadRequest(refus);
                }
            }

            var modifiedCategories = new HashSet<string>();

            var jsonBefore = new Dictionary<string, string>();
            var jsonAfter = new Dictionary<string, string>();

            void Check(string key, string newValue, string label, string category, bool isSecret = false)
            {
                string oldValue = currentSettings.ContainsKey(key) ? currentSettings[key] : "";
                if (newValue == null) newValue = "";

                if (oldValue != newValue)
                {
                    modifiedCategories.Add(category);

                    jsonBefore[label] = isSecret ? "********" : oldValue;
                    jsonAfter[label] = isSecret ? "********" : newValue;
                }
            }


            Check("LogRetentionDays", dto.LogRetentionDays.ToString(), "Rétention Logs", "Général");

            Check("SmtpHost", dto.SmtpHost, "SMTP Host", "SMTP");
            Check("SmtpPort", dto.SmtpPort.ToString(), "SMTP Port", "SMTP");
            Check("SmtpUser", dto.SmtpUser, "SMTP User", "SMTP");
            if (!string.IsNullOrEmpty(dto.SmtpPass) && dto.SmtpPass != "●●●●●●●●") Check("SmtpPass", "CHANGED", "SMTP Password", "SMTP", true);
            Check("SmtpEnableSsl", dto.SmtpEnableSsl.ToString(), "SMTP SSL", "SMTP");
            Check("SmtpFromAddress", dto.SmtpFromAddress, "SMTP From", "SMTP");
            Check("NamingTemplate", dto.NamingTemplate, "Template Nom", "Nommage");
            Check("NamingEnabled", dto.NamingEnabled.ToString(), "Nommage Auto", "Nommage");
            Check("NamingSameShare", dto.NamingSameShare.ToString(), "Nom Partage", "Nommage");
            Check("Printer_DefaultDirectModeEnabled", dto.Printer_DefaultDirectModeEnabled.ToString(), "Mode Direct par défaut", "Impression");

            Check("PasswordExpirationDays", dto.PasswordExpirationDays.ToString(), "Expiration MDP", "Sécurité");
            Check("Security_IdleTimeoutMinutes", dto.IdleTimeoutMinutes.ToString(), "Déconnexion après inactivité", "Sécurité");
            Check("AdDomain", dto.AdDomain, "AD Domaine", "Active Directory");
            Check("AdBaseDn", dto.AdBaseDn, "AD BaseDN", "Active Directory");
            Check("AdLdapFilter", dto.AdLdapFilter, "AD Filtre", "Active Directory");
            Check("AdUseServiceAccount", dto.AdUseServiceAccount.ToString(), "AD Service Account", "Active Directory");
            Check("AdServiceUser", dto.AdServiceUser, "AD User", "Active Directory");
            if (!string.IsNullOrEmpty(dto.AdServicePassword) && dto.AdServicePassword != "●●●●●●●●") Check("AdServicePassword", "CHANGED", "AD Password", "Active Directory", true);
            Check("Monitoring_Enabled", dto.Monitoring_Enabled.ToString(), "Supervision active", "Supervision");
            Check("Monitoring_IntervalMinutes", dto.Monitoring_IntervalMinutes.ToString(), "Intervalle de scan (min)", "Supervision");
            Check("Monitoring_StartHour", dto.Monitoring_StartHour.ToString(), "Heure de début du scan", "Supervision");
            Check("Monitoring_EndHour", dto.Monitoring_EndHour.ToString(), "Heure de fin du scan", "Supervision");
            Check("Monitoring_ScanOnWeekends", dto.Monitoring_ScanOnWeekends.ToString(), "Scan le week-end", "Supervision");
            if (dto.Monitoring_SupplyLeadTimeDays is >= 1 and <= 180) Check("Monitoring_SupplyLeadTimeDays", dto.Monitoring_SupplyLeadTimeDays.ToString(), "Délai d'approvisionnement (jours)", "Supervision");
            if (dto.Monitoring_LowThresholdPercent is >= 1 and <= 99) Check("Monitoring_LowThresholdPercent", dto.Monitoring_LowThresholdPercent.ToString(), "Seuil « bas » des consommables (%)", "Supervision");
            Check("Monitoring_IncludeOffline", dto.Monitoring_IncludeOffline.ToString(), "Inclure Offline dans export API", "Monitoring");
            Check("Monitoring_IncludeWarning", dto.Monitoring_IncludeWarning.ToString(), "Inclure Warning dans export API", "Monitoring");
            Check("Monitoring_IncludeCritical", dto.Monitoring_IncludeCritical.ToString(), "Inclure Critical dans export API", "Monitoring");
            Check("Monitoring_IncludeArchived", dto.Monitoring_IncludeArchived.ToString(), "Inclure Archivées dans export API", "Monitoring");

            if (dto.LogRetentionDays > 0) await UpdateSetting("LogRetentionDays", dto.LogRetentionDays.ToString());

            await UpdateSetting("SmtpHost", dto.SmtpHost);
            await UpdateSetting("SmtpPort", dto.SmtpPort.ToString());
            await UpdateSetting("SmtpUser", dto.SmtpUser);
            if (!string.IsNullOrEmpty(dto.SmtpPass) && dto.SmtpPass != "●●●●●●●●") await UpdateSetting("SmtpPass", dto.SmtpPass);
            await UpdateSetting("SmtpEnableSsl", dto.SmtpEnableSsl.ToString());
            await UpdateSetting("SmtpFromAddress", dto.SmtpFromAddress);

            await UpdateSetting("NamingTemplate", dto.NamingTemplate);
            await UpdateSetting("NamingEnabled", dto.NamingEnabled.ToString());
            await UpdateSetting("NamingSameShare", dto.NamingSameShare.ToString());
            await UpdateSetting("Printer_DefaultDirectModeEnabled", dto.Printer_DefaultDirectModeEnabled.ToString());
            if (dto.PasswordExpirationDays >= 0) await UpdateSetting("PasswordExpirationDays", dto.PasswordExpirationDays.ToString());
            if (dto.IdleTimeoutMinutes is >= 0 and <= 1440) await UpdateSetting("Security_IdleTimeoutMinutes", dto.IdleTimeoutMinutes.ToString());

            await UpdateSetting("AdDomain", dto.AdDomain);
            await UpdateSetting("AdBaseDn", dto.AdBaseDn);
            await UpdateSetting("AdLdapFilter", dto.AdLdapFilter);
            await UpdateSetting("AdUseServiceAccount", dto.AdUseServiceAccount.ToString());
            await UpdateSetting("AdServiceUser", dto.AdServiceUser);
            if (!string.IsNullOrEmpty(dto.AdServicePassword) && dto.AdServicePassword != "●●●●●●●●") await UpdateSetting("AdServicePassword", dto.AdServicePassword);
            await UpdateSetting("Monitoring_Enabled", dto.Monitoring_Enabled.ToString());
            await UpdateSetting("Monitoring_IntervalMinutes", dto.Monitoring_IntervalMinutes.ToString());
            await UpdateSetting("Monitoring_StartHour", dto.Monitoring_StartHour.ToString());
            await UpdateSetting("Monitoring_EndHour", dto.Monitoring_EndHour.ToString());
            await UpdateSetting("Monitoring_ScanOnWeekends", dto.Monitoring_ScanOnWeekends.ToString());
            if (dto.Monitoring_SupplyLeadTimeDays is >= 1 and <= 180) await UpdateSetting("Monitoring_SupplyLeadTimeDays", dto.Monitoring_SupplyLeadTimeDays.ToString());
            if (dto.Monitoring_LowThresholdPercent is >= 1 and <= 99) await UpdateSetting("Monitoring_LowThresholdPercent", dto.Monitoring_LowThresholdPercent.ToString());
            await UpdateSetting("Monitoring_IncludeOffline", dto.Monitoring_IncludeOffline.ToString());
            await UpdateSetting("Monitoring_IncludeWarning", dto.Monitoring_IncludeWarning.ToString());
            await UpdateSetting("Monitoring_IncludeCritical", dto.Monitoring_IncludeCritical.ToString());
            await UpdateSetting("Monitoring_IncludeArchived", dto.Monitoring_IncludeArchived.ToString());


            if (modifiedCategories.Any())
            {
                string summary = $"Mise à jour configuration : {string.Join(" + ", modifiedCategories)}";

                _auditService.LogCustomAudit(
                    "CONFIG_UPDATE",
                    summary,
                    User.Identity?.Name,
                    "Configuration Serveur",
                    jsonBefore,
                    jsonAfter,
                    "WARNING"
                );

                await _context.SaveChangesAsync();
            }

            // Nouveau mot de passe ou nouveau compte de service : fin de la pause posée après un refus de l'annuaire
            if (adAccountChanged) AdServiceAccount.Reset();

            return Ok(new { Message = "Configuration sauvegardée avec succès." });
        }

        /// <summary>
        /// Essaie le compte de service auprès de l'annuaire. Motif du refus (mot de passe incorrect, compte verrouillé…),
        /// ou null si le compte est accepté ou si l'annuaire est injoignable (l'enregistrement reste alors possible).
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static string? CheckServiceAccount(string domain, string serviceUser, string password)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(domain, @"^[A-Za-z0-9]([A-Za-z0-9.-]{0,252})$")) return "Nom de domaine invalide.";
            string user = serviceUser.Contains('\\') || serviceUser.Contains('@') ? serviceUser : $"{serviceUser}@{domain}";
            try
            {
                AdServiceAccount.Bind(domain, user, password);
                return null;
            }
            catch (Exception ex)
            {
                var reason = AdServiceAccount.RejectionReason(ex);
                if (reason == null) return null;
                reason = AdServiceAccount.Refine(reason, domain, user);
                return $"Compte de service refusé par l'annuaire ({reason}) : rien n'a été enregistré. " +
                       (AdServiceAccount.IsLocked(reason) ? "Déverrouillez le compte dans l'Active Directory, puis réessayez." : "Vérifiez le compte et son mot de passe.");
            }
        }

        private async Task UpdateSetting(string key, string value)
        {
            // Les secrets sont stockés chiffrés (audit #9)
            if (SecretProtector.IsSecret(key)) value = _secrets.Protect(value);

            var setting = await _context.ServerSettings.FindAsync(key);
            if (setting != null)
                setting.Value = value ?? "";
            else
                _context.ServerSettings.Add(new ServerSetting { Key = key, Value = value ?? "", Description = "Auto-generated" });
        }

        [HttpPost("TestEmail")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public async Task<IActionResult> TestEmail([FromBody] TestEmailDto dto)
        {
            try
            {
                // Mot de passe laissé masqué : on réutilise celui enregistré, uniquement vers le serveur SMTP enregistré
                string password = dto.Password;
                if (IsEmptyOrMasked(password))
                {
                    var savedHost = _context.ServerSettings.Find("SmtpHost")?.Value;
                    if (!string.IsNullOrWhiteSpace(savedHost) && !string.Equals(savedHost.Trim(), dto.Host?.Trim(), StringComparison.OrdinalIgnoreCase))
                        return BadRequest("Pour tester un autre serveur SMTP que celui enregistré, saisissez son mot de passe.");
                    password = _secrets.Unprotect(_context.ServerSettings.Find("SmtpPass")?.Value);
                }
                await _emailService.SendTestEmailAsync(dto.Host ?? "", dto.Port, dto.User, password, dto.Ssl, dto.From, dto.To);
                return Ok(new { Message = "Connexion SMTP réussie !" });
            }
            catch (Exception ex) { return BadRequest("Echec du test SMTP : " + ex.Message); }
        }

        [HttpPost("TestAd")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public IActionResult TestAd([FromBody] TestAdDto dto)
        {
            if (!OperatingSystem.IsWindows()) return BadRequest("Le serveur doit tourner sous Windows.");
            dto.UseServiceAccount = !string.IsNullOrWhiteSpace(dto.ServiceUser); // comme la connexion et la recherche AD
            var domainError = CheckAdTestTarget(dto.Domain, dto.UseServiceAccount, dto.ServicePassword);
            if (domainError != null) return BadRequest(domainError);

            try
            {
                ContextType contextType = ContextType.Domain;
                string finalPass = dto.ServicePassword;
                if (dto.UseServiceAccount && IsEmptyOrMasked(finalPass))
                {
                    var saved = _context.ServerSettings.Find("AdServicePassword");
                    if (saved != null) finalPass = _secrets.Unprotect(saved.Value);
                }

                string finalUser = dto.ServiceUser;
                if (dto.UseServiceAccount && !string.IsNullOrEmpty(finalUser) && !finalUser.Contains("\\") && !finalUser.Contains("@"))
                {
                    finalUser = $"{finalUser}@{dto.Domain}";
                }

                string server;
                if (dto.UseServiceAccount)
                {
                    // Liaison LDAP directe : distingue un compte verrouillé ou désactivé d'un mot de passe faux
                    server = AdServiceAccount.Bind(dto.Domain, finalUser, finalPass);
                }
                else
                {
                    using var context = new PrincipalContext(contextType, dto.Domain);
                    server = context.ConnectedServer;
                }
                return Ok(new { Message = $"Succès ! Connecté au contrôleur : {server}" });
            }
            catch (Exception ex)
            {
                // Verrouillé ou mot de passe faux : dit lequel (avant : « nom d'utilisateur ou mot de passe incorrect » même verrouillé)
                var reason = AdServiceAccount.RejectionReason(ex);
                if (reason != null && dto.UseServiceAccount)
                {
                    string who = dto.ServiceUser.Contains('\\') || dto.ServiceUser.Contains('@') ? dto.ServiceUser : $"{dto.ServiceUser}@{dto.Domain}";
                    reason = AdServiceAccount.Refine(reason, dto.Domain, who);
                }
                if (reason != null && !dto.UseServiceAccount)
                    return BadRequest($"Échec : le compte du serveur (identité du pool IIS) a été refusé par l'annuaire. Renseignez le compte de service.");
                return BadRequest(reason != null ? $"Échec : compte de service refusé par l'annuaire ({reason}). {DescribeTestedAccount(dto.ServiceUser, dto.Domain, dto.ServicePassword)}" : $"Échec connexion AD : {ex.Message}");
            }
        }

        [HttpPost("TestAdFilter")]
        [Authorize(Policy = "SETTINGS_MANAGE")]
        public IActionResult TestAdFilter([FromBody] TestAdFilterDto dto)
        {
            if (!OperatingSystem.IsWindows()) return Ok(new { Success = false, Message = "Windows requis." });
            // Comme la connexion et la recherche AD : compte de service dès qu'un identifiant est renseigné. Avant, ce test
            // suivait l'ancien interrupteur (resté à « non », plus affiché) et interrogeait l'annuaire avec le compte du serveur
            dto.UseServiceAccount = !string.IsNullOrWhiteSpace(dto.ServiceUser);

            var domainError = CheckAdTestTarget(dto.Domain, dto.UseServiceAccount, dto.ServicePassword);
            if (domainError != null) return Ok(new { Success = false, Message = domainError });

            string? normalizedFilter = LdapFilterNormalizer.Normalize(dto.Filter);
            if (!string.IsNullOrWhiteSpace(dto.Filter) && normalizedFilter == null)
                return Ok(new { Success = false, Message = LdapFilterError });

            // Domaine et DN de base saisis : chemin reconstruit et contrôlé (B76)
            string? ldapPath = LdapPathBuilder.Build(dto.Domain, dto.BaseDn);
            if (ldapPath == null)
                return Ok(new { Success = false, Message = "DN de base invalide : attendu « OU=…,DC=…,DC=… » (écrire \\, pour une virgule dans un nom)." });

            // Caractères invisibles (espace insécable, marques de mise en forme copiées depuis Outlook ou Teams) retirés
            string rawQuery = dto.TestUserQuery ?? "";
            dto.TestUserQuery = AuthService.CleanLogin(rawQuery);
            bool invisibleRemoved = dto.TestUserQuery != rawQuery.Trim();

            try
            {
                string finalPass = dto.ServicePassword;
                if (dto.UseServiceAccount && IsEmptyOrMasked(finalPass))
                {
                    var saved = _context.ServerSettings.Find("AdServicePassword");
                    if (saved != null) finalPass = _secrets.Unprotect(saved.Value);
                }

                string finalUser = dto.ServiceUser;
                if (dto.UseServiceAccount && !string.IsNullOrEmpty(finalUser) && !finalUser.Contains("\\") && !finalUser.Contains("@"))
                {
                    finalUser = $"{finalUser}@{dto.Domain}";
                }

                using DirectoryEntry entry = dto.UseServiceAccount
                    ? new DirectoryEntry(ldapPath, finalUser, finalPass, AuthenticationTypes.Secure)
                    : new DirectoryEntry(ldapPath, null, null, AuthenticationTypes.Secure);

                using DirectorySearcher searcher = new DirectorySearcher(entry);
                string configFilter = normalizedFilter ?? "(objectClass=user)";

                // Compte cherché comme à la connexion : adresse (mail ou userPrincipalName), DOMAINE\identifiant ou identifiant seul.
                // Filtre final relu lui aussi : le nom testé est échappé puis l'ensemble reconstruit
                string? finalFilter = string.IsNullOrWhiteSpace(dto.TestUserQuery)
                    ? configFilter
                    : LdapFilterNormalizer.Normalize($"(&{configFilter}{AccountClause(dto.TestUserQuery)})");
                if (finalFilter == null) return Ok(new { Success = false, Message = "Nom à rechercher invalide." });
                searcher.Filter = finalFilter;

                searcher.SizeLimit = 1;
                foreach (var prop in new[] { "name", "sAMAccountName", "mail", "userPrincipalName" }) searcher.PropertiesToLoad.Add(prop);
                var result = searcher.FindOne();
                string invisibleNote = invisibleRemoved ? " (des caractères invisibles ont été retirés de la saisie)" : "";

                if (result == null)
                {
                    if (string.IsNullOrWhiteSpace(dto.TestUserQuery))
                        return Ok(new { Success = false, Message = "Aucun objet trouvé avec ce DN de base et ce filtre." });

                    string message = $"Aucun compte « {dto.TestUserQuery} »{invisibleNote} ({DescribeAccountLookup(dto.TestUserQuery)}) sous le DN de base « {dto.BaseDn} »{(string.IsNullOrWhiteSpace(dto.Filter) ? "" : " avec ce filtre")}.";
                    if (dto.TestUserQuery.Contains('@'))
                        message += " " + DiagnoseAddressLookup(dto.TestUserQuery, entry, LdapPathBuilder.Build(dto.Domain, null),
                            dto.UseServiceAccount ? finalUser : null, dto.UseServiceAccount ? finalPass : null);
                    else
                        message += " Vérifiez l'identifiant, le DN de base et le filtre.";
                    return Ok(new { Success = false, Message = message });
                }

                string First(string prop) => result.Properties[prop].Count > 0 ? result.Properties[prop][0]?.ToString() ?? "" : "";
                string name = First("name") is { Length: > 0 } n ? n : "Inconnu";
                string login = First("sAMAccountName");
                if (string.IsNullOrEmpty(login) || string.IsNullOrWhiteSpace(dto.TestUserQuery))
                    return Ok(new { Success = true, Message = $"✅ SUCCÈS : Objet '{name}' trouvé !" });

                // Ce que le compte de service lit : une adresse vide ici alors qu'elle existe dans l'annuaire signale un droit
                // de lecture manquant (la connexion par e-mail échouerait alors)
                string mail = First("mail"), upn = First("userPrincipalName");
                string seen = $"Vu par le compte de service : e-mail « {(mail.Length > 0 ? mail : "vide ou illisible")} », UPN « {(upn.Length > 0 ? upn : "vide ou illisible")} ».";
                return Ok(new { Success = true, Message = $"✅ SUCCÈS : Compte '{name}' trouvé (identifiant de connexion : {login}){invisibleNote}. Il peut se connecter à la console. {seen}" });
            }
            catch (Exception ex)
            {
                var reason = AdServiceAccount.RejectionReason(ex);
                if (reason == null) return Ok(new { Success = false, Message = $"Erreur LDAP : {ex.Message}" });
                if (!dto.UseServiceAccount)
                    return Ok(new { Success = false, Message = "Le compte du serveur (identité du pool IIS) a été refusé par l'annuaire : renseignez le compte de service." });

                string who = dto.ServiceUser.Contains('\\') || dto.ServiceUser.Contains('@') ? dto.ServiceUser : $"{dto.ServiceUser}@{dto.Domain}";
                reason = AdServiceAccount.Refine(reason, dto.Domain, who);
                return Ok(new { Success = false, Message = $"Compte de service refusé par l'annuaire ({reason}) : la recherche n'a pas pu être faite. {DescribeTestedAccount(dto.ServiceUser, dto.Domain, dto.ServicePassword)}" });
            }
        }

        // Même règle que la connexion (AuthService.AddressFilter) : une adresse est cherchée dans mail, userPrincipalName et proxyAddresses,
        // « DOMAINE\identifiant » et l'identifiant seul dans sAMAccountName
        private static string AccountClause(string query)
        {
            string q = query.Trim();
            if (q.Contains('@')) return AuthService.AddressFilter(q);
            if (q.Contains('\\')) q = q[(q.LastIndexOf('\\') + 1)..];
            return $"(sAMAccountName={SecurityHelper.EscapeLdapFilter(q)})";
        }

        /// <summary>
        /// Adresse introuvable : refait la recherche attribut par attribut, sans le filtre de connexion, sous le DN de base
        /// puis dans tout le domaine, avec les mêmes identifiants. Distingue un compte exclu par le filtre ou situé hors du
        /// DN de base d'une adresse que le compte de service ne peut pas lire.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static string DiagnoseAddressLookup(string address, DirectoryEntry baseEntry, string? domainLdapPath, string? user, string? password)
        {
            string safe = SecurityHelper.EscapeLdapFilter(address);
            string[] attributes = { "mail", "userPrincipalName" };

            List<string> FoundIn(DirectoryEntry root) => attributes.Where(a =>
            {
                try
                {
                    using var s = new DirectorySearcher(root, $"(&(objectClass=user)({a}={safe}))", new[] { "distinguishedName" }) { SizeLimit = 1 };
                    return s.FindOne() != null;
                }
                catch { return false; }
            }).ToList();

            var underBase = FoundIn(baseEntry);
            if (underBase.Count > 0)
                return $"Diagnostic : sans le filtre LDAP, l'adresse est trouvée sous le DN de base ({string.Join(", ", underBase)}) : c'est le filtre qui exclut ce compte.";

            if (domainLdapPath != null)
            {
                using var domainEntry = new DirectoryEntry(domainLdapPath, user, password, AuthenticationTypes.Secure);
                var inDomain = FoundIn(domainEntry);
                if (inDomain.Count > 0)
                    return $"Diagnostic : l'adresse est trouvée dans le domaine ({string.Join(", ", inDomain)}), mais pas sous le DN de base : le compte est dans une autre OU.";
            }

            return "Diagnostic : le compte de service ne trouve cette adresse ni dans l'e-mail ni dans l'UPN, nulle part dans le domaine, même sans le filtre LDAP. " +
                   "Si le compte possède bien cette adresse, le compte de service ne peut probablement pas lire ces attributs : relancez le test avec l'identifiant " +
                   "de connexion, le résultat indique ce que le compte de service lit.";
        }

        private static string DescribeAccountLookup(string query)
            => query.Contains('@') ? "adresse cherchée dans l'e-mail, le nom de connexion principal (UPN) et les adresses Exchange (proxyAddresses)" : "identifiant de connexion, sAMAccountName";

        private static bool IsEmptyOrMasked(string? value) => string.IsNullOrEmpty(value) || value == "●●●●●●●●";

        // Compte et origine du mot de passe présentés à l'annuaire, pour comprendre un refus (mot de passe rempli
        // automatiquement par le navigateur, par exemple)
        private static string DescribeTestedAccount(string serviceUser, string domain, string typedPassword)
        {
            string who = serviceUser.Contains('\\') || serviceUser.Contains('@') ? serviceUser : $"{serviceUser}@{domain}";
            return IsEmptyOrMasked(typedPassword)
                ? $"Compte essayé : {who}, avec le mot de passe enregistré."
                : $"Compte essayé : {who}, avec le mot de passe saisi dans la page (videz le champ pour essayer le mot de passe enregistré).";
        }

        // Sans mot de passe saisi, le test s'authentifie avec un secret du serveur (mot de passe AD enregistré ou compte machine) :
        // il est alors limité au domaine enregistré, pour qu'on ne puisse pas envoyer ce secret vers un serveur tiers.
        private string? CheckAdTestTarget(string? domain, bool useServiceAccount, string? typedPassword)
        {
            if (string.IsNullOrWhiteSpace(domain) || !System.Text.RegularExpressions.Regex.IsMatch(domain, @"^[A-Za-z0-9]([A-Za-z0-9.-]{0,252})$"))
                return "Nom de domaine invalide.";

            bool usesServerSecret = !useServiceAccount || IsEmptyOrMasked(typedPassword);
            if (!usesServerSecret) return null;

            var savedDomain = _context.ServerSettings.Find("AdDomain")?.Value;
            if (!string.IsNullOrWhiteSpace(savedDomain) && !string.Equals(savedDomain.Trim(), domain.Trim(), StringComparison.OrdinalIgnoreCase))
                return "Pour tester un autre domaine que celui enregistré, saisissez le mot de passe du compte de service.";

            return null;
        }

        private const string LdapFilterError = "Filtre LDAP invalide : vérifiez les parenthèses, les noms d'attributs et les caractères spéciaux (écrire \\28, \\29, \\2a, \\5c pour ( ) * \\ dans une valeur).";
    }

    public class SettingsUpdateDto
    {
        public int LogRetentionDays { get; set; } = 180;
        public string SmtpHost { get; set; } = "";
        public int SmtpPort { get; set; } = 25;
        public string SmtpUser { get; set; } = "";
        public string SmtpPass { get; set; } = "";
        public bool SmtpEnableSsl { get; set; } = false;
        public string SmtpFromAddress { get; set; } = "";
        public string NamingTemplate { get; set; } = "";
        public bool NamingEnabled { get; set; } = false;
        public bool NamingSameShare { get; set; } = false;
        public bool Printer_DefaultDirectModeEnabled { get; set; }
        public int PasswordExpirationDays { get; set; }
        public int IdleTimeoutMinutes { get; set; } = 30;
        public string AdDomain { get; set; } = "";
        public string AdBaseDn { get; set; } = "";
        public string AdLdapFilter { get; set; } = "";
        public bool AdUseServiceAccount { get; set; } = false;
        public string AdServiceUser { get; set; } = "";
        public string AdServicePassword { get; set; } = "";
        public bool Monitoring_Enabled { get; set; } = true;
        public int Monitoring_IntervalMinutes { get; set; } = 60;
        public int Monitoring_StartHour { get; set; } = 8;
        public int Monitoring_EndHour { get; set; } = 18;
        public bool Monitoring_ScanOnWeekends { get; set; } = true;
        public int Monitoring_LowThresholdPercent { get; set; } = 20;
        public int Monitoring_SupplyLeadTimeDays { get; set; } = 14;
        public bool Monitoring_IncludeOffline { get; set; } = true;
        public bool Monitoring_IncludeWarning { get; set; } = true;
        public bool Monitoring_IncludeCritical { get; set; } = true;
        public bool Monitoring_IncludeArchived { get; set; } = false;
    }

    public class TestEmailDto { public string Host { get; set; } = ""; public int Port { get; set; } public string User { get; set; } = ""; public string Password { get; set; } = ""; public bool Ssl { get; set; } public string From { get; set; } = ""; public string To { get; set; } = ""; }
    public class TestAdDto { public string Domain { get; set; } = ""; public bool UseServiceAccount { get; set; } public string ServiceUser { get; set; } = ""; public string ServicePassword { get; set; } = ""; }
    public class TestAdFilterDto { public string Domain { get; set; } = ""; public string BaseDn { get; set; } = ""; public string Filter { get; set; } = ""; public string TestUserQuery { get; set; } = ""; public bool UseServiceAccount { get; set; } public string ServiceUser { get; set; } = ""; public string ServicePassword { get; set; } = ""; }
}