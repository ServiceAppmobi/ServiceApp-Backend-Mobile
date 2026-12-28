using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.IO;
using Microsoft.Data.SqlClient;
using System.Linq;
using Newtonsoft.Json;
using NLog;

namespace RoyalApps.Areas.api.Receptionist
{
    /// <summary>
    /// SQL Server-backed store for AI Receptionist tenants, configs, calls, and bookings.
    /// Automatically creates tables in DefaultConnection on first access and falls back to
    /// thread-safe in-memory storage if SQL is unavailable in local dev.
    /// </summary>
    public sealed class ReceptionistStore
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        public static readonly ReceptionistStore Instance = new ReceptionistStore();

        private readonly object _schemaLock = new object();
        private bool _schemaEnsured;
        private bool _sqlAvailable;
        private bool _sqlConfigured;
        private DateTime _lastSchemaAttemptUtc = DateTime.MinValue;

        // Bound every SQL wait well below the apps' 10-12s HTTP timeouts.
        // Previously a dead/slow SQL Server blocked each request for the
        // default 15s connect + 30s command timeout (and EnsureSchema
        // retried the full DDL under a lock on EVERY request while SQL
        // was down), so the apps timed out and showed "No connection"
        // even though the backend was up.
        private const int SqlConnectTimeoutSeconds = 5;
        private const int SqlCommandTimeoutSeconds = 8;
        private static readonly TimeSpan SchemaRetryInterval = TimeSpan.FromSeconds(60);

        // Thread-safe fallback cache when SQL connection is not configured (e.g. local dev)
        private readonly ConcurrentDictionary<string, ReceptionistTenantRecord> _memTenants =
            new ConcurrentDictionary<string, ReceptionistTenantRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, List<ReceptionistCallDto>> _memCalls =
            new ConcurrentDictionary<string, List<ReceptionistCallDto>>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, List<ReceptionistBookingDto>> _memBookings =
            new ConcurrentDictionary<string, List<ReceptionistBookingDto>>(StringComparer.OrdinalIgnoreCase);

        // Authoritative catalog: per-country Stripe monthly Prices embedded
        // as a JSON resource (Receptionist/receptionist-plans.json). The
        // catalog was regenerated from the live Stripe account after the
        // regional products (EU_WEST/EU_EAST/WORLD_MID/...) were replaced by
        // per-country products: every supported country has its own
        // starter/pro/scale prices (100/300/800 minutes). Price IDs are not
        // secret. App plan Id "business" is the Stripe "scale" tier.
        private const string CatalogFallbackCountry = "US";

        private static readonly List<ReceptionistPlanDto> Catalog = LoadCatalog();

        private static readonly Dictionary<string, List<ReceptionistPlanDto>> PlansByCountry =
            Catalog.GroupBy(p => p.Country ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                   .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        public static readonly List<ReceptionistPlanDto> Plans = Catalog;

        private static List<ReceptionistPlanDto> LoadCatalog()
        {
            var asm = typeof(ReceptionistStore).Assembly;
            var resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("receptionist-plans.json", StringComparison.OrdinalIgnoreCase));
            if (resourceName == null)
                throw new InvalidOperationException("Embedded receptionist-plans.json resource is missing.");
            using (var stream = asm.GetManifestResourceStream(resourceName))
            using (var reader = new StreamReader(stream))
            {
                return JsonConvert.DeserializeObject<List<ReceptionistPlanDto>>(reader.ReadToEnd())
                       ?? new List<ReceptionistPlanDto>();
            }
        }

        // ISO 3166-1 alpha-3 -> alpha-2 for every country in the catalog, so
        // e.g. country=BRA prices as BR instead of silently falling back.
        private static readonly Dictionary<string, string> Alpha3ToAlpha2 =
            new Dictionary<string, string>
            {
                { "AND", "AD" },
                { "ARE", "AE" },
                { "AFG", "AF" },
                { "ATG", "AG" },
                { "ALB", "AL" },
                { "ARM", "AM" },
                { "AGO", "AO" },
                { "ARG", "AR" },
                { "AUT", "AT" },
                { "AUS", "AU" },
                { "AZE", "AZ" },
                { "BIH", "BA" },
                { "BRB", "BB" },
                { "BGD", "BD" },
                { "BEL", "BE" },
                { "BFA", "BF" },
                { "BGR", "BG" },
                { "BHR", "BH" },
                { "BDI", "BI" },
                { "BEN", "BJ" },
                { "BRN", "BN" },
                { "BOL", "BO" },
                { "BRA", "BR" },
                { "BHS", "BS" },
                { "BTN", "BT" },
                { "BWA", "BW" },
                { "BLR", "BY" },
                { "BLZ", "BZ" },
                { "CAN", "CA" },
                { "COD", "CD" },
                { "CAF", "CF" },
                { "COG", "CG" },
                { "CHE", "CH" },
                { "CIV", "CI" },
                { "CHL", "CL" },
                { "CMR", "CM" },
                { "CHN", "CN" },
                { "COL", "CO" },
                { "CRI", "CR" },
                { "CPV", "CV" },
                { "CYP", "CY" },
                { "CZE", "CZ" },
                { "DEU", "DE" },
                { "DJI", "DJ" },
                { "DNK", "DK" },
                { "DMA", "DM" },
                { "DOM", "DO" },
                { "DZA", "DZ" },
                { "ECU", "EC" },
                { "EST", "EE" },
                { "EGY", "EG" },
                { "ERI", "ER" },
                { "ESP", "ES" },
                { "ETH", "ET" },
                { "FIN", "FI" },
                { "FJI", "FJ" },
                { "FSM", "FM" },
                { "FRA", "FR" },
                { "GAB", "GA" },
                { "GBR", "GB" },
                { "GRD", "GD" },
                { "GEO", "GE" },
                { "GHA", "GH" },
                { "GMB", "GM" },
                { "GIN", "GN" },
                { "GNQ", "GQ" },
                { "GRC", "GR" },
                { "GTM", "GT" },
                { "GNB", "GW" },
                { "GUY", "GY" },
                { "HND", "HN" },
                { "HRV", "HR" },
                { "HTI", "HT" },
                { "HUN", "HU" },
                { "IDN", "ID" },
                { "IRL", "IE" },
                { "ISR", "IL" },
                { "IND", "IN" },
                { "IRQ", "IQ" },
                { "ISL", "IS" },
                { "ITA", "IT" },
                { "JAM", "JM" },
                { "JOR", "JO" },
                { "JPN", "JP" },
                { "KEN", "KE" },
                { "KGZ", "KG" },
                { "KHM", "KH" },
                { "KIR", "KI" },
                { "COM", "KM" },
                { "KNA", "KN" },
                { "KOR", "KR" },
                { "KWT", "KW" },
                { "KAZ", "KZ" },
                { "LAO", "LA" },
                { "LBN", "LB" },
                { "LCA", "LC" },
                { "LIE", "LI" },
                { "LKA", "LK" },
                { "LBR", "LR" },
                { "LSO", "LS" },
                { "LTU", "LT" },
                { "LUX", "LU" },
                { "LVA", "LV" },
                { "LBY", "LY" },
                { "MAR", "MA" },
                { "MCO", "MC" },
                { "MDA", "MD" },
                { "MNE", "ME" },
                { "MDG", "MG" },
                { "MHL", "MH" },
                { "MKD", "MK" },
                { "MLI", "ML" },
                { "MMR", "MM" },
                { "MNG", "MN" },
                { "MRT", "MR" },
                { "MLT", "MT" },
                { "MUS", "MU" },
                { "MDV", "MV" },
                { "MWI", "MW" },
                { "MEX", "MX" },
                { "MYS", "MY" },
                { "MOZ", "MZ" },
                { "NAM", "NA" },
                { "NER", "NE" },
                { "NGA", "NG" },
                { "NIC", "NI" },
                { "NLD", "NL" },
                { "NOR", "NO" },
                { "NPL", "NP" },
                { "NRU", "NR" },
                { "NZL", "NZ" },
                { "OMN", "OM" },
                { "PAN", "PA" },
                { "PER", "PE" },
                { "PNG", "PG" },
                { "PHL", "PH" },
                { "PAK", "PK" },
                { "POL", "PL" },
                { "PSE", "PS" },
                { "PRT", "PT" },
                { "PLW", "PW" },
                { "PRY", "PY" },
                { "QAT", "QA" },
                { "ROU", "RO" },
                { "SRB", "RS" },
                { "RUS", "RU" },
                { "RWA", "RW" },
                { "SAU", "SA" },
                { "SLB", "SB" },
                { "SYC", "SC" },
                { "SDN", "SD" },
                { "SWE", "SE" },
                { "SGP", "SG" },
                { "SVN", "SI" },
                { "SVK", "SK" },
                { "SLE", "SL" },
                { "SMR", "SM" },
                { "SEN", "SN" },
                { "SOM", "SO" },
                { "SUR", "SR" },
                { "SSD", "SS" },
                { "STP", "ST" },
                { "SLV", "SV" },
                { "SYR", "SY" },
                { "SWZ", "SZ" },
                { "TCD", "TD" },
                { "TGO", "TG" },
                { "THA", "TH" },
                { "TJK", "TJ" },
                { "TLS", "TL" },
                { "TKM", "TM" },
                { "TUN", "TN" },
                { "TUR", "TR" },
                { "TTO", "TT" },
                { "TUV", "TV" },
                { "TWN", "TW" },
                { "TZA", "TZ" },
                { "UKR", "UA" },
                { "UGA", "UG" },
                { "USA", "US" },
                { "URY", "UY" },
                { "UZB", "UZ" },
                { "VAT", "VA" },
                { "VCT", "VC" },
                { "VEN", "VE" },
                { "VNM", "VN" },
                { "VUT", "VU" },
                { "WSM", "WS" },
                { "XKX", "XK" },
                { "YEM", "YE" },
                { "ZAF", "ZA" },
                { "ZMB", "ZM" },
                { "ZWE", "ZW" },
            };

        public static string NormalizeCountry(string country)
        {
            if (string.IsNullOrWhiteSpace(country)) return null;
            var c = country.Trim().ToUpperInvariant();
            if (c.Length == 2 && c.All(char.IsLetter)) return c;
            string alpha2;
            if (c.Length == 3 && Alpha3ToAlpha2.TryGetValue(c, out alpha2)) return alpha2;
            return null;
        }

        private static ReceptionistPlanDto CloneForCountry(ReceptionistPlanDto p, string country, string region)
        {
            return new ReceptionistPlanDto
            {
                Id = p.Id, Name = p.Name, Tier = p.Tier, PriceBrl = p.PriceBrl,
                Minutes = p.Minutes, StripePriceId = p.StripePriceId, Interval = p.Interval,
                Country = country, Region = region, Currency = p.Currency,
                Amount = p.Amount, AmountMinor = p.AmountMinor,
                Languages = p.Languages == null ? new List<string> { "en" } : new List<string>(p.Languages)
            };
        }

        // Plans for a country (default BR for back-compat). Countries without
        // their own Stripe prices fall back to the US catalog. Returns clones
        // so per-request Country never mutates the shared catalog.
        public static List<ReceptionistPlanDto> PlansForCountry(string country)
        {
            var c = NormalizeCountry(country);
            var catalogCountry = string.IsNullOrWhiteSpace(country) ? "BR"
                : c != null && PlansByCountry.ContainsKey(c) ? c : CatalogFallbackCountry;
            var label = c ?? (string.IsNullOrWhiteSpace(country) ? "BR" : country.Trim().ToUpperInvariant());
            var plans = PlansByCountry.TryGetValue(catalogCountry, out var list) && list.Count > 0
                ? list
                : PlansByCountry[CatalogFallbackCountry];
            return plans.Select(p => CloneForCountry(p, label, catalogCountry)).ToList();
        }

        public static ReceptionistPlanDto FindPlan(string planId, string country)
        {
            if (string.IsNullOrWhiteSpace(planId)) return null;
            var id = planId.Trim().ToLowerInvariant();
            if (id == "scale") id = "business";
            return PlansForCountry(country).FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public static ReceptionistPlanDto FindPlanByPriceId(string priceId)
        {
            if (string.IsNullOrWhiteSpace(priceId)) return null;
            return Plans.FirstOrDefault(p => string.Equals(p.StripePriceId, priceId, StringComparison.Ordinal));
        }

        public static readonly List<ReceptionistVoiceOptionDto> CuratedVoices = new List<ReceptionistVoiceOptionDto>
        {
            new ReceptionistVoiceOptionDto { Id = "Aoede", Name = "Sofia (Aoede) — Warm & Natural", Gender = "female", Style = "warm", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Kore", Name = "Clara (Kore) — Clear & Professional", Gender = "female", Style = "professional", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Leda", Name = "Elena (Leda) — Friendly & Energetic", Gender = "female", Style = "friendly", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Zephyr", Name = "Maya (Zephyr) — Calm & Empathetic", Gender = "female", Style = "calm", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Puck", Name = "Lucas (Puck) — Upbeat & Conversational", Gender = "male", Style = "friendly", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Charon", Name = "Mateo (Charon) — Deep & Confident", Gender = "male", Style = "professional", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } },
            new ReceptionistVoiceOptionDto { Id = "Fenrir", Name = "Rafael (Fenrir) — Direct & Steady", Gender = "male", Style = "calm", Languages = new List<string> { "pt-BR", "es-ES", "en-US", "fr-FR", "pl-PL", "de-DE", "it-IT", "nl-NL" } }
        };

        private ReceptionistStore() { }

        private string GetConnectionString()
        {
            var envCs = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
            if (!string.IsNullOrWhiteSpace(envCs) && !envCs.Contains("__SQL_CONNECTION_STRING__") && !envCs.Contains("REPLACE_ON_SERVER"))
                return envCs;
            var cs = System.Configuration.ConfigurationManager.ConnectionStrings["DefaultConnection"];
            if (cs == null || string.IsNullOrWhiteSpace(cs.ConnectionString) || cs.ConnectionString.Contains("__SQL_CONNECTION_STRING__") || cs.ConnectionString.Contains("REPLACE_ON_SERVER"))
                return null;
            return cs.ConnectionString;
        }

        private string GetConnectionStringWithTimeout()
        {
            var raw = GetConnectionString();
            if (string.IsNullOrEmpty(raw)) return raw;
            try
            {
                var builder = new SqlConnectionStringBuilder(raw);
                if (builder.ConnectTimeout <= 0 || builder.ConnectTimeout > SqlConnectTimeoutSeconds)
                    builder.ConnectTimeout = SqlConnectTimeoutSeconds;
                return builder.ConnectionString;
            }
            catch
            {
                return raw;
            }
        }

        // SQL is configured (production) but currently unreachable: fail
        // fast instead of silently using the empty in-memory fallback,
        // which made existing tenants look deleted (401 -> apps unlink
        // and lose the tenant key / subscription link). Callers turn
        // this into 503 JSON so clients keep the link and retry. The
        // in-memory fallback remains only when no SQL is configured at
        // all (local dev), as before.
        private void ThrowIfSqlUnavailable()
        {
            if (_sqlConfigured && !_sqlAvailable)
                throw new InvalidOperationException("Receptionist store temporarily unavailable.");
        }

        public static string DefaultTwilioNumber()
        {
            var num = Environment.GetEnvironmentVariable("Integrations__Twilio__FromPhoneNumber");
            if (string.IsNullOrWhiteSpace(num)) num = Environment.GetEnvironmentVariable("TWILIO_PHONE_NUMBER");
            if (string.IsNullOrWhiteSpace(num)) num = System.Configuration.ConfigurationManager.AppSettings["TwilioPhoneNumber"];
            return string.IsNullOrWhiteSpace(num) ? "+19546338254" : num.Trim();
        }

        private void EnsureSchema()
        {
            if (_schemaEnsured && _sqlAvailable) return;
            // While SQL is down, retry the schema check at most once a
            // minute instead of on every request under the lock.
            if (_schemaEnsured && _sqlConfigured && !_sqlAvailable
                && DateTime.UtcNow - _lastSchemaAttemptUtc < SchemaRetryInterval)
                return;
            lock (_schemaLock)
            {
                if (_schemaEnsured && _sqlAvailable) return;
                if (_schemaEnsured && _sqlConfigured && !_sqlAvailable
                    && DateTime.UtcNow - _lastSchemaAttemptUtc < SchemaRetryInterval)
                    return;
                _lastSchemaAttemptUtc = DateTime.UtcNow;
                var connStr = GetConnectionStringWithTimeout();
                if (string.IsNullOrEmpty(connStr))
                {
                    _sqlConfigured = false;
                    _sqlAvailable = false;
                    _schemaEnsured = true;
                    return;
                }
                _sqlConfigured = true;

                try
                {
                    using (var conn = new SqlConnection(connStr))
                    {
                        conn.Open();
                        var ddl = @"
IF OBJECT_ID('dbo.ReceptionistTenants', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ReceptionistTenants (
        TenantId NVARCHAR(64) NOT NULL PRIMARY KEY,
        OwnerUserId NVARCHAR(128) NULL,
        ApiKey NVARCHAR(128) NOT NULL,
        TwilioNumber NVARCHAR(32) NULL,
        PlanId NVARCHAR(32) NOT NULL DEFAULT 'free',
        MinutesUsed INT NOT NULL DEFAULT 0,
        MinutesLimit INT NOT NULL DEFAULT 15,
        StripeCustomerId NVARCHAR(128) NULL,
        StripeSubscriptionId NVARCHAR(128) NULL,
        PaymentFailed BIT NOT NULL DEFAULT 0,
        ApnsToken NVARCHAR(256) NULL,
        FcmToken NVARCHAR(256) NULL,
        ConfigJson NVARCHAR(MAX) NULL,
        PaidUntilUtc DATETIME2 NULL,
        CreatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        UpdatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_ReceptionistTenants_Owner ON dbo.ReceptionistTenants(OwnerUserId);
    CREATE INDEX IX_ReceptionistTenants_Twilio ON dbo.ReceptionistTenants(TwilioNumber);
END

IF COL_LENGTH('dbo.ReceptionistTenants', 'PaidUntilUtc') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD PaidUntilUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.ReceptionistTenants', 'StripePriceId') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD StripePriceId NVARCHAR(128) NULL;
IF COL_LENGTH('dbo.ReceptionistTenants', 'SubscriptionStatus') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD SubscriptionStatus NVARCHAR(64) NULL;
IF COL_LENGTH('dbo.ReceptionistTenants', 'CurrentPeriodEndUtc') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD CurrentPeriodEndUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.ReceptionistTenants', 'CancelAtPeriodEnd') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD CancelAtPeriodEnd BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.ReceptionistTenants', 'Country') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD Country NVARCHAR(8) NULL;
IF COL_LENGTH('dbo.ReceptionistTenants', 'Region') IS NULL
    ALTER TABLE dbo.ReceptionistTenants ADD Region NVARCHAR(16) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReceptionistTenants_StripeSubscription' AND object_id = OBJECT_ID('dbo.ReceptionistTenants'))
    CREATE INDEX IX_ReceptionistTenants_StripeSubscription ON dbo.ReceptionistTenants(StripeSubscriptionId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_ReceptionistTenants_StripeCustomer' AND object_id = OBJECT_ID('dbo.ReceptionistTenants'))
    CREATE INDEX IX_ReceptionistTenants_StripeCustomer ON dbo.ReceptionistTenants(StripeCustomerId);

IF OBJECT_ID('dbo.ReceptionistCalls', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ReceptionistCalls (
        CallId NVARCHAR(64) NOT NULL PRIMARY KEY,
        TenantId NVARCHAR(64) NOT NULL,
        CallerName NVARCHAR(128) NOT NULL,
        CallerPhone NVARCHAR(64) NULL,
        ServiceName NVARCHAR(256) NULL,
        StartedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        DateLabel NVARCHAR(128) NULL,
        Status NVARCHAR(32) NOT NULL DEFAULT 'answered',
        DurationSeconds INT NOT NULL DEFAULT 0,
        Summary NVARCHAR(MAX) NULL,
        CalendarNote NVARCHAR(512) NULL,
        RecordingUrl NVARCHAR(512) NULL,
        TranscriptJson NVARCHAR(MAX) NULL
    );
    CREATE INDEX IX_ReceptionistCalls_Tenant ON dbo.ReceptionistCalls(TenantId, StartedAtUtc DESC);
END

IF OBJECT_ID('dbo.ReceptionistBookings', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ReceptionistBookings (
        BookingId NVARCHAR(64) NOT NULL PRIMARY KEY,
        TenantId NVARCHAR(64) NOT NULL,
        CallerName NVARCHAR(128) NOT NULL,
        CallerPhone NVARCHAR(64) NOT NULL,
        CallerEmail NVARCHAR(128) NULL,
        StartsAtIso NVARCHAR(64) NOT NULL,
        Mode NVARCHAR(32) NOT NULL DEFAULT 'ai_phone',
        Status NVARCHAR(32) NOT NULL DEFAULT 'confirmed',
        Notes NVARCHAR(MAX) NULL,
        CreatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_ReceptionistBookings_Tenant ON dbo.ReceptionistBookings(TenantId, CreatedAtUtc DESC);
END";
                        using (var cmd = new SqlCommand(ddl, conn))
                        {
                            cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                            cmd.ExecuteNonQuery();
                        }
                    }
                    _sqlAvailable = true;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "ReceptionistStore: SQL schema initialization failed; store unavailable until retry.");
                    _sqlAvailable = false;
                }
                finally
                {
                    _schemaEnsured = true;
                }
            }
        }

        public ReceptionistTenantRecord ProvisionOrGetByOwner(string ownerUserId, string businessName, string ownerName, string phone, string language)
        {
            EnsureSchema();
            ThrowIfSqlUnavailable();
            if (!string.IsNullOrWhiteSpace(ownerUserId))
            {
                var existing = GetTenantByOwner(ownerUserId);
                if (existing != null) return existing;
            }

            var cfg = ReceptionistConfigDto.CreateDefault();
            if (!string.IsNullOrWhiteSpace(businessName)) cfg.BusinessName = businessName.Trim();
            if (!string.IsNullOrWhiteSpace(ownerName)) cfg.OwnerName = ownerName.Trim();
            if (!string.IsNullOrWhiteSpace(phone)) cfg.TransferNumber = phone.Trim();
            if (!string.IsNullOrWhiteSpace(language)) cfg.VoiceLanguage = NormalizeBcp47(language);

            var record = new ReceptionistTenantRecord
            {
                TenantId = Guid.NewGuid().ToString("D"),
                OwnerUserId = ownerUserId,
                ApiKey = Guid.NewGuid().ToString("N"),
                TwilioNumber = DefaultTwilioNumber(),
                PlanId = "free",
                MinutesUsed = 0,
                MinutesLimit = 15,
                PaymentFailed = false,
                CreatedAtUtc = DateTime.UtcNow,
                Config = cfg
            };

            SaveTenant(record);
            return record;
        }

        public ReceptionistTenantRecord GetTenant(string tenantId)
        {
            if (string.IsNullOrWhiteSpace(tenantId)) return null;
            EnsureSchema();
            ThrowIfSqlUnavailable();

            if (!_sqlAvailable)
            {
                ReceptionistTenantRecord mem;
                return _memTenants.TryGetValue(tenantId, out mem) ? mem : null;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP 1 * FROM dbo.ReceptionistTenants WHERE TenantId = @id", conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    cmd.Parameters.AddWithValue("@id", tenantId);
                    using (var r = cmd.ExecuteReader())
                    {
                        return r.Read() ? ReadTenant(r) : null;
                    }
                }
            }
        }

        public ReceptionistTenantRecord GetTenantByOwner(string ownerUserId)
        {
            if (string.IsNullOrWhiteSpace(ownerUserId)) return null;
            EnsureSchema();
            ThrowIfSqlUnavailable();

            if (!_sqlAvailable)
            {
                return _memTenants.Values.FirstOrDefault(t => string.Equals(t.OwnerUserId, ownerUserId, StringComparison.OrdinalIgnoreCase));
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP 1 * FROM dbo.ReceptionistTenants WHERE OwnerUserId = @owner ORDER BY CreatedAtUtc ASC", conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    cmd.Parameters.AddWithValue("@owner", ownerUserId);
                    using (var r = cmd.ExecuteReader())
                    {
                        return r.Read() ? ReadTenant(r) : null;
                    }
                }
            }
        }

        public ReceptionistTenantRecord FindTenantByPhoneNumber(string phoneNumber)
        {
            EnsureSchema();
            var raw = (phoneNumber ?? "").Trim();
            var normalized = NormalizeDigits(raw);

            if (!_sqlAvailable)
            {
                var exact = _memTenants.Values.FirstOrDefault(t =>
                    NormalizeDigits(t.TwilioNumber) == normalized ||
                    (t.Config != null && NormalizeDigits(t.Config.TransferNumber) == normalized));
                return exact ?? _memTenants.Values.FirstOrDefault();
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                // Fast indexed lookup by TwilioNumber (avoids full-table scan and JSON deserialization)
                if (!string.IsNullOrEmpty(raw))
                {
                    using (var cmd = new SqlCommand(
                        "SELECT TOP 1 * FROM dbo.ReceptionistTenants WHERE TwilioNumber = @raw OR TwilioNumber = @plus ORDER BY UpdatedAtUtc DESC", conn))
                    {
                        cmd.Parameters.AddWithValue("@raw", raw);
                        cmd.Parameters.AddWithValue("@plus", "+" + normalized);
                        using (var r = cmd.ExecuteReader())
                        {
                            if (r.Read()) return ReadTenant(r);
                        }
                    }
                }

                // Fallback: most recently updated tenant
                using (var fallbackCmd = new SqlCommand("SELECT TOP 1 * FROM dbo.ReceptionistTenants ORDER BY UpdatedAtUtc DESC", conn))
                using (var r = fallbackCmd.ExecuteReader())
                {
                    return r.Read() ? ReadTenant(r) : null;
                }
            }
        }

        /// <summary>
        /// Prunes call transcripts older than retentionDays to keep SQL Express (izarzadcaprod2) well within its 10 GB limit.
        /// </summary>
        public int PruneOldCalls(int retentionDays = 90)
        {
            EnsureSchema();
            if (!_sqlAvailable || retentionDays < 7) return 0;
            try
            {
                using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
                {
                    conn.Open();
                    using (var cmd = new SqlCommand("DELETE FROM dbo.ReceptionistCalls WHERE StartedAtUtc < DATEADD(day, -@days, SYSUTCDATETIME())", conn))
                    {
                        cmd.Parameters.AddWithValue("@days", retentionDays);
                        return cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "ReceptionistStore: PruneOldCalls failed.");
                return 0;
            }
        }

        public void SaveTenant(ReceptionistTenantRecord tenant)
        {
            if (tenant == null) return;
            EnsureSchema();
            ThrowIfSqlUnavailable();
            if (tenant.Config == null) tenant.Config = ReceptionistConfigDto.CreateDefault();
            var configJson = JsonConvert.SerializeObject(tenant.Config);

            if (!_sqlAvailable)
            {
                _memTenants[tenant.TenantId] = tenant;
                return;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                var sql = @"
MERGE dbo.ReceptionistTenants AS target
USING (SELECT @TenantId AS TenantId) AS src
ON target.TenantId = src.TenantId
WHEN MATCHED THEN
    UPDATE SET
        OwnerUserId = @OwnerUserId,
        ApiKey = @ApiKey,
        TwilioNumber = @TwilioNumber,
        PlanId = @PlanId,
        MinutesUsed = @MinutesUsed,
        MinutesLimit = @MinutesLimit,
        StripeCustomerId = @StripeCustomerId,
        StripeSubscriptionId = @StripeSubscriptionId,
        StripePriceId = @StripePriceId,
        SubscriptionStatus = @SubscriptionStatus,
        CurrentPeriodEndUtc = @CurrentPeriodEndUtc,
        CancelAtPeriodEnd = @CancelAtPeriodEnd,
        Country = @Country,
        Region = @Region,
        PaymentFailed = @PaymentFailed,
        ApnsToken = @ApnsToken,
        FcmToken = @FcmToken,
        ConfigJson = @ConfigJson,
        PaidUntilUtc = @PaidUntilUtc,
        UpdatedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT (TenantId, OwnerUserId, ApiKey, TwilioNumber, PlanId, MinutesUsed, MinutesLimit, StripeCustomerId, StripeSubscriptionId, StripePriceId, SubscriptionStatus, CurrentPeriodEndUtc, CancelAtPeriodEnd, Country, Region, PaymentFailed, ApnsToken, FcmToken, ConfigJson, PaidUntilUtc)
    VALUES (@TenantId, @OwnerUserId, @ApiKey, @TwilioNumber, @PlanId, @MinutesUsed, @MinutesLimit, @StripeCustomerId, @StripeSubscriptionId, @StripePriceId, @SubscriptionStatus, @CurrentPeriodEndUtc, @CancelAtPeriodEnd, @Country, @Region, @PaymentFailed, @ApnsToken, @FcmToken, @ConfigJson, @PaidUntilUtc);";
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@TenantId", tenant.TenantId);
                    cmd.Parameters.AddWithValue("@OwnerUserId", (object)tenant.OwnerUserId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ApiKey", tenant.ApiKey);
                    cmd.Parameters.AddWithValue("@TwilioNumber", (object)tenant.TwilioNumber ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@PlanId", tenant.PlanId ?? "free");
                    cmd.Parameters.AddWithValue("@MinutesUsed", tenant.MinutesUsed);
                    cmd.Parameters.AddWithValue("@MinutesLimit", tenant.MinutesLimit);
                    cmd.Parameters.AddWithValue("@StripeCustomerId", (object)tenant.StripeCustomerId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@StripeSubscriptionId", (object)tenant.StripeSubscriptionId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@StripePriceId", (object)tenant.StripePriceId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SubscriptionStatus", (object)tenant.SubscriptionStatus ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@CurrentPeriodEndUtc", (object)tenant.CurrentPeriodEndUtc ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@CancelAtPeriodEnd", tenant.CancelAtPeriodEnd);
                    cmd.Parameters.AddWithValue("@Country", (object)tenant.Country ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@Region", (object)tenant.Region ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@PaymentFailed", tenant.PaymentFailed);
                    cmd.Parameters.AddWithValue("@ApnsToken", (object)tenant.ApnsToken ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@FcmToken", (object)tenant.FcmToken ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ConfigJson", configJson);
                    cmd.Parameters.AddWithValue("@PaidUntilUtc", (object)tenant.PaidUntilUtc ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public void SaveCall(string tenantId, ReceptionistCallDto call, int durationSeconds)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || call == null) return;
            EnsureSchema();
            if (string.IsNullOrWhiteSpace(call.Id)) call.Id = Guid.NewGuid().ToString("D");

            var tenant = GetTenant(tenantId);
            if (tenant != null && durationSeconds > 0)
            {
                var billedMinutes = Math.Max(1, (int)Math.Ceiling(durationSeconds / 60.0));
                tenant.MinutesUsed += billedMinutes;
                SaveTenant(tenant);
            }

            if (!_sqlAvailable)
            {
                var list = _memCalls.GetOrAdd(tenantId, _ => new List<ReceptionistCallDto>());
                lock (list)
                {
                    list.RemoveAll(c => c.Id == call.Id);
                    list.Insert(0, call);
                }
                return;
            }

            var transcriptJson = call.Transcript != null ? JsonConvert.SerializeObject(call.Transcript) : null;
            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                var sql = @"
MERGE dbo.ReceptionistCalls AS target
USING (SELECT @CallId AS CallId) AS src
ON target.CallId = src.CallId
WHEN MATCHED THEN
    UPDATE SET
        CallerName = @CallerName,
        CallerPhone = @CallerPhone,
        ServiceName = @ServiceName,
        DateLabel = @DateLabel,
        Status = @Status,
        DurationSeconds = @DurationSeconds,
        Summary = @Summary,
        CalendarNote = @CalendarNote,
        RecordingUrl = @RecordingUrl,
        TranscriptJson = @TranscriptJson
WHEN NOT MATCHED THEN
    INSERT (CallId, TenantId, CallerName, CallerPhone, ServiceName, DateLabel, Status, DurationSeconds, Summary, CalendarNote, RecordingUrl, TranscriptJson)
    VALUES (@CallId, @TenantId, @CallerName, @CallerPhone, @ServiceName, @DateLabel, @Status, @DurationSeconds, @Summary, @CalendarNote, @RecordingUrl, @TranscriptJson);";
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@CallId", call.Id);
                    cmd.Parameters.AddWithValue("@TenantId", tenantId);
                    cmd.Parameters.AddWithValue("@CallerName", call.Name ?? "Caller");
                    cmd.Parameters.AddWithValue("@CallerPhone", (object)call.Phone ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ServiceName", (object)call.Service ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@DateLabel", (object)call.DateLabel ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@Status", call.Status ?? "answered");
                    cmd.Parameters.AddWithValue("@DurationSeconds", durationSeconds);
                    cmd.Parameters.AddWithValue("@Summary", (object)call.Summary ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@CalendarNote", (object)call.CalendarNote ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@RecordingUrl", (object)call.RecordingUrl ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@TranscriptJson", (object)transcriptJson ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public bool UpdateCallStatus(string tenantId, string callId, string status)
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(callId)) return false;
            EnsureSchema();
            var normalized = (status ?? "answered").Trim().ToLowerInvariant();
            if (normalized != "answered" && normalized != "missed" && normalized != "callback")
                normalized = "answered";

            if (!_sqlAvailable)
            {
                List<ReceptionistCallDto> list;
                if (_memCalls.TryGetValue(tenantId, out list))
                {
                    lock (list)
                    {
                        var found = list.FirstOrDefault(c => c.Id == callId);
                        if (found == null) return false;
                        found.Status = normalized;
                        return true;
                    }
                }
                return false;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("UPDATE dbo.ReceptionistCalls SET Status = @st WHERE TenantId = @tid AND CallId = @cid", conn))
                {
                    cmd.Parameters.AddWithValue("@st", normalized);
                    cmd.Parameters.AddWithValue("@tid", tenantId);
                    cmd.Parameters.AddWithValue("@cid", callId);
                    return cmd.ExecuteNonQuery() > 0;
                }
            }
        }

        public List<ReceptionistCallDto> ListCalls(string tenantId, int limit = 50)
        {
            EnsureSchema();
            if (!_sqlAvailable)
            {
                List<ReceptionistCallDto> list;
                if (_memCalls.TryGetValue(tenantId, out list))
                {
                    lock (list) { return list.Take(limit).ToList(); }
                }
                return new List<ReceptionistCallDto>();
            }

            var result = new List<ReceptionistCallDto>();
            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP (@lim) * FROM dbo.ReceptionistCalls WHERE TenantId = @tid ORDER BY StartedAtUtc DESC", conn))
                {
                    cmd.Parameters.AddWithValue("@lim", limit);
                    cmd.Parameters.AddWithValue("@tid", tenantId);
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var startedUtc = r.GetDateTime(r.GetOrdinal("StartedAtUtc"));
                            var durSec = r.GetInt32(r.GetOrdinal("DurationSeconds"));
                            var transcriptStr = r["TranscriptJson"] as string;
                            List<ReceptionistTranscriptLineDto> lines = null;
                            if (!string.IsNullOrWhiteSpace(transcriptStr))
                            {
                                try { lines = JsonConvert.DeserializeObject<List<ReceptionistTranscriptLineDto>>(transcriptStr); }
                                catch { lines = null; }
                            }
                            result.Add(new ReceptionistCallDto
                            {
                                Id = r["CallId"] as string,
                                Name = r["CallerName"] as string ?? "Caller",
                                Phone = r["CallerPhone"] as string,
                                Service = r["ServiceName"] as string ?? "General inquiry",
                                Time = startedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                                DateLabel = r["DateLabel"] as string ?? startedUtc.ToString("dd/MM HH:mm"),
                                Status = r["Status"] as string ?? "answered",
                                Duration = string.Format("{0:00}:{1:00}", durSec / 60, durSec % 60),
                                Summary = r["Summary"] as string,
                                CalendarNote = r["CalendarNote"] as string,
                                RecordingUrl = r["RecordingUrl"] as string,
                                Transcript = lines
                            });
                        }
                    }
                }
            }
            return result;
        }

        public bool HasCallSince(string tenantId, DateTime sinceUtc)
        {
            EnsureSchema();
            if (!_sqlAvailable)
            {
                List<ReceptionistCallDto> list;
                if (_memCalls.TryGetValue(tenantId, out list))
                {
                    lock (list)
                    {
                        return list.Any(c =>
                        {
                            DateTime dt;
                            return DateTime.TryParse(c.Time, out dt) && dt.ToUniversalTime() >= sinceUtc;
                        });
                    }
                }
                return false;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT COUNT(1) FROM dbo.ReceptionistCalls WHERE TenantId = @tid AND StartedAtUtc >= @since", conn))
                {
                    cmd.Parameters.AddWithValue("@tid", tenantId);
                    cmd.Parameters.AddWithValue("@since", sinceUtc);
                    return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
                }
            }
        }

        public ReceptionistBookingDto SaveBooking(string tenantId, ReceptionistBookingDto booking)
        {
            EnsureSchema();
            if (string.IsNullOrWhiteSpace(booking.Id)) booking.Id = Guid.NewGuid().ToString("D");
            if (string.IsNullOrWhiteSpace(booking.Mode)) booking.Mode = "ai_phone";
            if (string.IsNullOrWhiteSpace(booking.Status)) booking.Status = "confirmed";

            if (!_sqlAvailable)
            {
                var list = _memBookings.GetOrAdd(tenantId, _ => new List<ReceptionistBookingDto>());
                lock (list) { list.Insert(0, booking); }
                return booking;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                var sql = @"
INSERT INTO dbo.ReceptionistBookings (BookingId, TenantId, CallerName, CallerPhone, CallerEmail, StartsAtIso, Mode, Status, Notes)
VALUES (@BookingId, @TenantId, @CallerName, @CallerPhone, @CallerEmail, @StartsAtIso, @Mode, @Status, @Notes);";
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("@BookingId", booking.Id);
                    cmd.Parameters.AddWithValue("@TenantId", tenantId);
                    cmd.Parameters.AddWithValue("@CallerName", booking.CallerName ?? "Client");
                    cmd.Parameters.AddWithValue("@CallerPhone", booking.CallerPhone ?? "");
                    cmd.Parameters.AddWithValue("@CallerEmail", (object)booking.CallerEmail ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@StartsAtIso", booking.StartsAt ?? DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-ddTHH:mm:ssZ"));
                    cmd.Parameters.AddWithValue("@Mode", booking.Mode);
                    cmd.Parameters.AddWithValue("@Status", booking.Status);
                    cmd.Parameters.AddWithValue("@Notes", (object)booking.Notes ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
            }
            return booking;
        }

        public List<ReceptionistBookingDto> ListBookings(string tenantId, int limit = 50)
        {
            EnsureSchema();
            if (!_sqlAvailable)
            {
                List<ReceptionistBookingDto> list;
                if (_memBookings.TryGetValue(tenantId, out list))
                {
                    lock (list) { return list.Take(limit).ToList(); }
                }
                return new List<ReceptionistBookingDto>();
            }

            var result = new List<ReceptionistBookingDto>();
            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP (@lim) * FROM dbo.ReceptionistBookings WHERE TenantId = @tid ORDER BY CreatedAtUtc DESC", conn))
                {
                    cmd.Parameters.AddWithValue("@lim", limit);
                    cmd.Parameters.AddWithValue("@tid", tenantId);
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            result.Add(new ReceptionistBookingDto
                            {
                                Id = r["BookingId"] as string,
                                CallerName = r["CallerName"] as string ?? "Client",
                                CallerPhone = r["CallerPhone"] as string ?? "",
                                CallerEmail = r["CallerEmail"] as string,
                                StartsAt = r["StartsAtIso"] as string ?? "",
                                Mode = r["Mode"] as string ?? "ai_phone",
                                Status = r["Status"] as string ?? "confirmed",
                                Notes = r["Notes"] as string
                            });
                        }
                    }
                }
            }
            return result;
        }

        private static bool HasColumn(IDataRecord r, string name)
        {
            for (var i = 0; i < r.FieldCount; i++)
                if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public ReceptionistTenantRecord FindTenantByStripeSubscriptionId(string subscriptionId)
        {
            if (string.IsNullOrWhiteSpace(subscriptionId)) return null;
            EnsureSchema();
            if (!_sqlAvailable)
                return _memTenants.Values.FirstOrDefault(t => string.Equals(t.StripeSubscriptionId, subscriptionId, StringComparison.Ordinal));
            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP 1 * FROM dbo.ReceptionistTenants WHERE StripeSubscriptionId = @id", conn))
                {
                    cmd.Parameters.AddWithValue("@id", subscriptionId);
                    using (var r = cmd.ExecuteReader()) { return r.Read() ? ReadTenant(r) : null; }
                }
            }
        }

        public ReceptionistTenantRecord FindTenantByStripeCustomerId(string customerId)
        {
            if (string.IsNullOrWhiteSpace(customerId)) return null;
            EnsureSchema();
            if (!_sqlAvailable)
                return _memTenants.Values.FirstOrDefault(t => string.Equals(t.StripeCustomerId, customerId, StringComparison.Ordinal));
            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT TOP 1 * FROM dbo.ReceptionistTenants WHERE StripeCustomerId = @id", conn))
                {
                    cmd.Parameters.AddWithValue("@id", customerId);
                    using (var r = cmd.ExecuteReader()) { return r.Read() ? ReadTenant(r) : null; }
                }
            }
        }

        // Server-side identity linkage for an AUTHENTICATED login, resolved
        // from the account tables by the token's own identifiers (user id
        // GUID / user name / e-mail claim) -- never from request-body
        // values, which any caller holding the shared app Api-Key could
        // forge. Tenants were historically provisioned with whatever the
        // app sent as user_id (login, e-mail, phone, iOS IDFV GUID,
        // "android-<id>"), while a login token carries the AspNetUsers
        // UserName + Id GUID and often no e-mail claim at all, so the
        // stored owner frequently does not literally match any claim.
        // The account row bridges those formats: it knows the same
        // person's e-mail, phone and Stripe customer/subscription.
        public sealed class ReceptionistAccountLinkage
        {
            // Every owner format this account may have provisioned with.
            public readonly List<string> OwnerIds = new List<string>();
            public string Email;
            public string Phone;
            public string StripeCustomerId;
            public string StripeSubscriptionId;

            internal void AddOwnerId(string value)
            {
                if (!string.IsNullOrWhiteSpace(value)
                    && !OwnerIds.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase))
                    OwnerIds.Add(value.Trim());
            }
        }

        // Best-effort: any failure (account tables in another database,
        // SQL down, schema drift) returns just the authenticated ids so
        // provisioning falls back to the previous behaviour instead of
        // failing. Never throws.
        public ReceptionistAccountLinkage GetAccountLinkage(IEnumerable<string> authenticatedIds)
        {
            var linkage = new ReceptionistAccountLinkage();
            var ids = (authenticatedIds ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();
            foreach (var id in ids) linkage.AddOwnerId(id);
            if (ids.Count == 0) return linkage;

            try
            {
                EnsureSchema();
                if (!_sqlAvailable) return linkage;
                var connStr = GetConnectionStringWithTimeout();
                if (string.IsNullOrEmpty(connStr)) return linkage;

                using (var conn = new SqlConnection(connStr))
                {
                    conn.Open();
                    // AspNetUserDetails: UserId/UserName/UserEmail/UserPhone
                    // plus the account's Stripe ids (see
                    // AspNetUserDetailsMap). Guarded by OBJECT_ID so a
                    // database without the table is a no-op, not an error.
                    QueryAccountLinkage(conn, ids,
                        "AspNetUserDetails", new[] { "UserId", "UserName" },
                        "SELECT TOP 5 UserId, UserName, UserEmail, UserPhone, StripeCustomerId, StripeSubscriptionId "
                        + "FROM dbo.AspNetUserDetails WHERE UserId IN ({0}) OR UserName IN ({0}) OR UserEmail IN ({0})",
                        r =>
                        {
                            linkage.AddOwnerId(r["UserId"]);
                            linkage.AddOwnerId(r["UserName"]);
                            linkage.AddOwnerId(r["UserEmail"]);
                            linkage.AddOwnerId(r["UserPhone"]);
                            linkage.AddOwnerId(NormalizeDigits(r["UserPhone"]));
                            if (string.IsNullOrWhiteSpace(linkage.Email))
                                linkage.Email = r["UserEmail"];
                            if (string.IsNullOrWhiteSpace(linkage.Phone))
                                linkage.Phone = r["UserPhone"];
                            if (string.IsNullOrWhiteSpace(linkage.StripeCustomerId))
                                linkage.StripeCustomerId = r["StripeCustomerId"];
                            if (string.IsNullOrWhiteSpace(linkage.StripeSubscriptionId))
                                linkage.StripeSubscriptionId = r["StripeSubscriptionId"];
                        });
                    // AspNetUsers (Identity): Id/UserName/Email/PhoneNumber.
                    QueryAccountLinkage(conn, ids,
                        "AspNetUsers", new[] { "Id", "UserName" },
                        "SELECT TOP 5 Id, UserName, Email, PhoneNumber "
                        + "FROM dbo.AspNetUsers WHERE Id IN ({0}) OR UserName IN ({0}) OR Email IN ({0})",
                        r =>
                        {
                            linkage.AddOwnerId(r["Id"]);
                            linkage.AddOwnerId(r["UserName"]);
                            linkage.AddOwnerId(r["Email"]);
                            linkage.AddOwnerId(r["PhoneNumber"]);
                            linkage.AddOwnerId(NormalizeDigits(r["PhoneNumber"]));
                            if (string.IsNullOrWhiteSpace(linkage.Email))
                                linkage.Email = r["Email"];
                            if (string.IsNullOrWhiteSpace(linkage.Phone))
                                linkage.Phone = r["PhoneNumber"];
                        });
                }
            }
            catch (Exception ex)
            {
                // Linkage is an optimisation for recovery, never a gate:
                // log and continue with the token's own identifiers.
                Log.Warn(ex, "ReceptionistStore: account linkage lookup failed; continuing with token identifiers only.");
            }
            return linkage;
        }

        // Applies readRow to at most ONE account row: the row matching a
        // strong identifier (user id GUID or user name) from the token,
        // or -- only when there is exactly one -- a row matching the
        // token e-mail. Merging several accounts' identifiers could let
        // one login claim another account's tenant, so ambiguity means
        // no linkage from this table (token identifiers still apply).
        private static void QueryAccountLinkage(
            SqlConnection conn, List<string> ids,
            string table, string[] strongColumns, string sqlTemplate,
            Action<Dictionary<string, string>> readRow)
        {
            try
            {
                using (var check = new SqlCommand(
                    "SELECT OBJECT_ID('dbo." + table + "', 'U')", conn))
                {
                    check.CommandTimeout = SqlCommandTimeoutSeconds;
                    if (check.ExecuteScalar() == DBNull.Value) return;
                }
                var placeholders = string.Join(", ", ids.Select((id, i) => "@id" + i));
                var rows = new List<Dictionary<string, string>>();
                using (var cmd = new SqlCommand(string.Format(sqlTemplate, placeholders), conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    for (var i = 0; i < ids.Count; i++)
                        cmd.Parameters.AddWithValue("@id" + i, ids[i]);
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var row = new Dictionary<string, string>(
                                StringComparer.OrdinalIgnoreCase);
                            for (var f = 0; f < r.FieldCount; f++)
                                row[r.GetName(f)] = r.IsDBNull(f) ? null : r.GetValue(f).ToString();
                            rows.Add(row);
                        }
                    }
                }
                if (rows.Count == 0) return;
                var strong = rows.Where(row => strongColumns.Any(col =>
                    row.ContainsKey(col) && row[col] != null
                    && ids.Contains(row[col].Trim(), StringComparer.OrdinalIgnoreCase))).ToList();
                Dictionary<string, string> chosen = null;
                if (strong.Count == 1) chosen = strong[0];
                else if (strong.Count == 0 && rows.Count == 1) chosen = rows[0];
                if (chosen != null) readRow(chosen);
                else Log.Warn("ReceptionistStore: ambiguous account linkage rows in "
                    + table + " (" + rows.Count + "); skipping linkage from it.");
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "ReceptionistStore: account linkage query on " + table + " failed; skipping it.");
            }
        }

        private static ReceptionistTenantRecord ReadTenant(IDataRecord r)
        {
            var cfgJson = r["ConfigJson"] as string;
            ReceptionistConfigDto cfg = null;
            if (!string.IsNullOrWhiteSpace(cfgJson))
            {
                try { cfg = JsonConvert.DeserializeObject<ReceptionistConfigDto>(cfgJson); }
                catch { cfg = null; }
            }
            return new ReceptionistTenantRecord
            {
                TenantId = r["TenantId"] as string,
                OwnerUserId = r["OwnerUserId"] as string,
                ApiKey = r["ApiKey"] as string,
                TwilioNumber = r["TwilioNumber"] as string ?? DefaultTwilioNumber(),
                PlanId = r["PlanId"] as string ?? "free",
                MinutesUsed = Convert.ToInt32(r["MinutesUsed"]),
                MinutesLimit = Convert.ToInt32(r["MinutesLimit"]),
                StripeCustomerId = r["StripeCustomerId"] as string,
                StripeSubscriptionId = r["StripeSubscriptionId"] as string,
                StripePriceId = HasColumn(r, "StripePriceId") ? r["StripePriceId"] as string : null,
                SubscriptionStatus = HasColumn(r, "SubscriptionStatus") ? r["SubscriptionStatus"] as string : null,
                CurrentPeriodEndUtc = HasColumn(r, "CurrentPeriodEndUtc") && r["CurrentPeriodEndUtc"] != DBNull.Value ? Convert.ToDateTime(r["CurrentPeriodEndUtc"]) : (DateTime?)null,
                CancelAtPeriodEnd = HasColumn(r, "CancelAtPeriodEnd") && r["CancelAtPeriodEnd"] != DBNull.Value && Convert.ToBoolean(r["CancelAtPeriodEnd"]),
                Country = HasColumn(r, "Country") ? r["Country"] as string : null,
                Region = HasColumn(r, "Region") ? r["Region"] as string : null,
                PaymentFailed = Convert.ToBoolean(r["PaymentFailed"]),
                ApnsToken = r["ApnsToken"] as string,
                FcmToken = r["FcmToken"] as string,
                CreatedAtUtc = Convert.ToDateTime(r["CreatedAtUtc"]),
                PaidUntilUtc = r["PaidUntilUtc"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(r["PaidUntilUtc"]),
                Config = cfg ?? ReceptionistConfigDto.CreateDefault()
            };
        }

        public static string NormalizeDigits(string phone)
        {
            if (string.IsNullOrWhiteSpace(phone)) return "";
            return new string(phone.Where(char.IsDigit).ToArray());
        }

        public static string NormalizeBcp47(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) return "pt-BR";
            var l = lang.Trim().ToLowerInvariant();
            if (l.StartsWith("pt")) return "pt-BR";
            if (l.StartsWith("es")) return "es-ES";
            if (l.StartsWith("fr")) return "fr-FR";
            if (l.StartsWith("pl")) return "pl-PL";
            if (l.StartsWith("de")) return "de-DE";
            if (l.StartsWith("it")) return "it-IT";
            if (l.StartsWith("nl")) return "nl-NL";
            if (l.StartsWith("en")) return "en-US";
            return lang.Trim();
        }
    }
}
