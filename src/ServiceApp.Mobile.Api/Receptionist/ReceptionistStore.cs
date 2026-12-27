using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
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
        private readonly ConcurrentDictionary<string, ReceptionistMessageStatusDto> _memMessages =
            new ConcurrentDictionary<string, ReceptionistMessageStatusDto>(StringComparer.OrdinalIgnoreCase);

        // Authoritative catalog: the 42 EXISTING live Stripe monthly Prices
        // (14 regions x starter/pro/scale, 100/300/800 minutes), embedded as
        // constants. Price IDs are not secret. App plan Id "business" is the
        // Stripe "Scale" tier. LATAM_USD prices are the Stripe products named
        // "Central America & Caribbean" and are also used, in USD, for the
        // South-American countries without their own price (AR BO EC PY VE).
        private static ReceptionistPlanDto Plan(string region, string tier, string name, int minutes,
            string priceId, string currency, long amountMinor, decimal amount)
        {
            return new ReceptionistPlanDto
            {
                Id = tier == "scale" ? "business" : tier,
                Name = name,
                Tier = tier,
                // Legacy field: only meaningful for BR; 0 elsewhere so old
                // clients never display a foreign amount as BRL.
                PriceBrl = region == "BR" ? (int)amount : 0,
                Minutes = minutes,
                StripePriceId = priceId,
                Interval = "month",
                Country = region.Length == 2 ? region : null,
                Region = region,
                Currency = currency,
                Amount = amount,
                AmountMinor = amountMinor,
                Languages = LanguagesForRegion(region)
            };
        }

        public static readonly List<ReceptionistPlanDto> Plans = new List<ReceptionistPlanDto>
        {
            Plan("BR", "starter", "Starter", 100, "price_1UjolIJfsGTuLiItSPrghggm", "brl", 9700L, 97m),
            Plan("BR", "pro", "Pro", 300, "price_1UjolJJfsGTuLiItEd0EgcGK", "brl", 19700L, 197m),
            Plan("BR", "scale", "Business", 800, "price_1UjolKJfsGTuLiIttHNspO5l", "brl", 39700L, 397m),
            Plan("CA", "starter", "Starter", 100, "price_1UkZ2oJfsGTuLiItgpsbOJz7", "cad", 6900L, 69m),
            Plan("CA", "pro", "Pro", 300, "price_1UkZ2oJfsGTuLiIthLoWMpGZ", "cad", 13900L, 139m),
            Plan("CA", "scale", "Business", 800, "price_1UkZ2pJfsGTuLiItj40hWWd2", "cad", 26900L, 269m),
            Plan("CL", "starter", "Starter", 100, "price_1UkZ3zJfsGTuLiIt1PTBfohc", "clp", 24900L, 24900m),
            Plan("CL", "pro", "Pro", 300, "price_1UkZ40JfsGTuLiItaluliUAX", "clp", 49900L, 49900m),
            Plan("CL", "scale", "Business", 800, "price_1UkZ41JfsGTuLiIttD5GBJgn", "clp", 99900L, 99900m),
            Plan("CO", "starter", "Starter", 100, "price_1UkZ43JfsGTuLiIth2wsmYJ1", "cop", 7990000L, 79900m),
            Plan("CO", "pro", "Pro", 300, "price_1UkZ44JfsGTuLiIt28x1ct1p", "cop", 15990000L, 159900m),
            Plan("CO", "scale", "Business", 800, "price_1UkZ44JfsGTuLiItpmXY1z55", "cop", 31990000L, 319900m),
            Plan("EU_EAST", "starter", "Starter", 100, "price_1UkZ5JJfsGTuLiItOtKbWgN9", "eur", 1900L, 19m),
            Plan("EU_EAST", "pro", "Pro", 300, "price_1UkZ5JJfsGTuLiItcjmbBH5a", "eur", 3900L, 39m),
            Plan("EU_EAST", "scale", "Business", 800, "price_1UkZ5KJfsGTuLiIt1JBNzYQr", "eur", 7900L, 79m),
            Plan("EU_WEST", "starter", "Starter", 100, "price_1UkZ49JfsGTuLiItALDaj4cb", "eur", 2900L, 29m),
            Plan("EU_WEST", "pro", "Pro", 300, "price_1UkZ49JfsGTuLiItPqBupzPD", "eur", 5900L, 59m),
            Plan("EU_WEST", "scale", "Business", 800, "price_1UkZ4AJfsGTuLiItH1VWzToV", "eur", 11900L, 119m),
            Plan("GB", "starter", "Starter", 100, "price_1UkZ4BJfsGTuLiIt2E6Evhkk", "gbp", 2900L, 29m),
            Plan("GB", "pro", "Pro", 300, "price_1UkZ5IJfsGTuLiIt8uUYlRoy", "gbp", 5900L, 59m),
            Plan("GB", "scale", "Business", 800, "price_1UkZ5IJfsGTuLiItwtte07WJ", "gbp", 11900L, 119m),
            Plan("LATAM_USD", "starter", "Starter", 100, "price_1UkZ3xJfsGTuLiItE77sT8xt", "usd", 2900L, 29m),
            Plan("LATAM_USD", "pro", "Pro", 300, "price_1UkZ3yJfsGTuLiItEaAopHnH", "usd", 5900L, 59m),
            Plan("LATAM_USD", "scale", "Business", 800, "price_1UkZ3zJfsGTuLiItm0yKapEH", "usd", 11900L, 119m),
            Plan("MX", "starter", "Starter", 100, "price_1UkZ2qJfsGTuLiIt5bsiMhIf", "mxn", 49900L, 499m),
            Plan("MX", "pro", "Pro", 300, "price_1UkZ2qJfsGTuLiItBDb5C9l6", "mxn", 99900L, 999m),
            Plan("MX", "scale", "Business", 800, "price_1UkZ2rJfsGTuLiItaApuCbSu", "mxn", 199900L, 1999m),
            Plan("PE", "starter", "Starter", 100, "price_1UkZ45JfsGTuLiItXM47jxxy", "pen", 6900L, 69m),
            Plan("PE", "pro", "Pro", 300, "price_1UkZ46JfsGTuLiItDjrNuJuK", "pen", 13900L, 139m),
            Plan("PE", "scale", "Business", 800, "price_1UkZ46JfsGTuLiIt15yhx5qJ", "pen", 27900L, 279m),
            Plan("PL", "starter", "Starter", 100, "price_1UkZ47JfsGTuLiItYql4CUPf", "pln", 9900L, 99m),
            Plan("PL", "pro", "Pro", 300, "price_1UkZ47JfsGTuLiIttMi1QE8v", "pln", 19900L, 199m),
            Plan("PL", "scale", "Business", 800, "price_1UkZ48JfsGTuLiItiGQ5vgmV", "pln", 39900L, 399m),
            Plan("US", "starter", "Starter", 100, "price_1UkZ2mJfsGTuLiItq3K5gvPy", "usd", 4900L, 49m),
            Plan("US", "pro", "Pro", 300, "price_1UkZ2nJfsGTuLiIts1Kmhckk", "usd", 9900L, 99m),
            Plan("US", "scale", "Business", 800, "price_1UkZ2nJfsGTuLiIt5FNNmgv0", "usd", 19900L, 199m),
            Plan("UY", "starter", "Starter", 100, "price_1UkZ41JfsGTuLiItlZXI54zz", "uyu", 99000L, 990m),
            Plan("UY", "pro", "Pro", 300, "price_1UkZ42JfsGTuLiIt6WVUCb3L", "uyu", 199000L, 1990m),
            Plan("UY", "scale", "Business", 800, "price_1UkZ42JfsGTuLiItMetJWPCw", "uyu", 399000L, 3990m),
            Plan("WORLD_MID", "starter", "Starter", 100, "price_1UkZ5LJfsGTuLiItvh7ju48M", "usd", 1900L, 19m),
            Plan("WORLD_MID", "pro", "Pro", 300, "price_1UkZ5LJfsGTuLiItY5a808az", "usd", 3900L, 39m),
            Plan("WORLD_MID", "scale", "Business", 800, "price_1UkZ5MJfsGTuLiItb6CwaL9o", "usd", 7900L, 79m),
        };

        // Country -> pricing region. Specific-country regions: BR CA CL CO GB
        // MX PE PL US UY. PL is specific and therefore NOT in EU_EAST.
        // LATAM_USD: Central America & Caribbean (BZ CR CU DO GT HN HT JM NI
        // PA PR SV TT BS BB) plus AR BO EC PY VE, billed in USD because they
        // have no own-currency Stripe price. WORLD_MID is the fallback for
        // every other ISO country.
        private static readonly HashSet<string> SpecificRegions = new HashSet<string>
            { "BR", "CA", "CL", "CO", "GB", "MX", "PE", "PL", "US", "UY" };
        private static readonly HashSet<string> EuWestCountries = new HashSet<string>
            { "AT", "BE", "DE", "ES", "FI", "FR", "GR", "IE", "IT", "LU", "MT", "NL", "PT", "CY" };
        private static readonly HashSet<string> EuEastCountries = new HashSet<string>
            { "AL", "BA", "BG", "BY", "CZ", "EE", "HR", "HU", "LT", "LV", "MD", "ME", "MK", "RO", "RS", "SI", "SK", "UA" };
        private static readonly HashSet<string> LatamUsdCountries = new HashSet<string>
            { "BZ", "CR", "CU", "DO", "GT", "HN", "HT", "JM", "NI", "PA", "PR", "SV", "TT", "BS", "BB",
              "AR", "BO", "EC", "PY", "VE" };

        // ISO 3166-1 alpha-3 -> alpha-2 for every country that maps to a
        // specific/regional price list, so e.g. country=BRA prices as BR
        // instead of falling through to WORLD_MID labelled as BR.
        private static readonly Dictionary<string, string> Alpha3ToAlpha2 =
            new Dictionary<string, string>
            {
                { "BRA", "BR" }, { "CAN", "CA" }, { "CHL", "CL" }, { "COL", "CO" },
                { "GBR", "GB" }, { "MEX", "MX" }, { "PER", "PE" }, { "POL", "PL" },
                { "USA", "US" }, { "URY", "UY" },
                { "AUT", "AT" }, { "BEL", "BE" }, { "DEU", "DE" }, { "ESP", "ES" },
                { "FIN", "FI" }, { "FRA", "FR" }, { "GRC", "GR" }, { "IRL", "IE" },
                { "ITA", "IT" }, { "LUX", "LU" }, { "MLT", "MT" }, { "NLD", "NL" },
                { "PRT", "PT" }, { "CYP", "CY" },
                { "ALB", "AL" }, { "BIH", "BA" }, { "BGR", "BG" }, { "BLR", "BY" },
                { "CZE", "CZ" }, { "EST", "EE" }, { "HRV", "HR" }, { "HUN", "HU" },
                { "LTU", "LT" }, { "LVA", "LV" }, { "MDA", "MD" }, { "MNE", "ME" },
                { "MKD", "MK" }, { "ROU", "RO" }, { "SRB", "RS" }, { "SVN", "SI" },
                { "SVK", "SK" }, { "UKR", "UA" },
                { "BLZ", "BZ" }, { "CRI", "CR" }, { "CUB", "CU" }, { "DOM", "DO" },
                { "GTM", "GT" }, { "HND", "HN" }, { "HTI", "HT" }, { "JAM", "JM" },
                { "NIC", "NI" }, { "PAN", "PA" }, { "PRI", "PR" }, { "SLV", "SV" },
                { "TTO", "TT" }, { "BHS", "BS" }, { "BRB", "BB" },
                { "ARG", "AR" }, { "BOL", "BO" }, { "ECU", "EC" }, { "PRY", "PY" },
                { "VEN", "VE" },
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

        public static string RegionForCountry(string country)
        {
            // No country supplied: BR, for back-compat with existing clients.
            if (string.IsNullOrWhiteSpace(country)) return "BR";
            var c = NormalizeCountry(country);
            if (c == null) return "WORLD_MID";
            if (SpecificRegions.Contains(c)) return c;
            if (EuWestCountries.Contains(c)) return "EU_WEST";
            if (EuEastCountries.Contains(c)) return "EU_EAST";
            if (LatamUsdCountries.Contains(c)) return "LATAM_USD";
            return "WORLD_MID";
        }

        // Gemini Live multilingual speech support. Keep the two-letter language
        // identifiers in the plan API for existing clients; the voice catalog
        // exposes BCP-47 locales for speechConfig.languageCode.
        private static readonly Dictionary<string, string> CountryLocales = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "BR", "pt-BR" }, { "PT", "pt-PT" }, { "AO", "pt-PT" }, { "MZ", "pt-PT" },
            { "ES", "es-ES" }, { "MX", "es-MX" }, { "AR", "es-AR" }, { "CL", "es-CL" },
            { "CO", "es-CO" }, { "PE", "es-PE" }, { "US", "en-US" }, { "CA", "en-CA" },
            { "GB", "en-GB" }, { "IE", "en-IE" }, { "AU", "en-AU" }, { "NZ", "en-NZ" },
            { "FR", "fr-FR" }, { "BE", "fr-BE" }, { "CH", "fr-CH" }, { "DE", "de-DE" },
            { "AT", "de-AT" }, { "IT", "it-IT" }, { "NL", "nl-NL" }, { "PL", "pl-PL" },
            { "JP", "ja-JP" }, { "KR", "ko-KR" }, { "CN", "zh-CN" }, { "TW", "zh-TW" },
            { "HK", "zh-HK" }, { "IN", "hi-IN" }, { "BD", "bn-BD" }, { "VN", "vi-VN" },
            { "TR", "tr-TR" }, { "RU", "ru-RU" }, { "EG", "ar-EG" }, { "SA", "ar-SA" },
            { "AE", "ar-AE" }, { "PK", "ur-PK" }, { "NG", "en-NG" }, { "ZA", "en-ZA" }
        };

        public static string DefaultVoiceLocale(string country, string requestedLanguage = null)
        {
            var requested = (requestedLanguage ?? "").Trim().Replace('_', '-');
            var normalized = NormalizeCountry(country);
            string locale;
            var countryLocale = normalized != null && CountryLocales.TryGetValue(normalized, out locale)
                ? locale : null;
            if (!string.IsNullOrWhiteSpace(requested))
            {
                if (requested.Length == 2)
                {
                    var regionCode = !string.IsNullOrWhiteSpace(countryLocale)
                        ? countryLocale.Split('-').Last()
                        : (requested.Equals("pt", StringComparison.OrdinalIgnoreCase) ? "BR"
                            : requested.Equals("es", StringComparison.OrdinalIgnoreCase) ? "ES"
                            : requested.Equals("fr", StringComparison.OrdinalIgnoreCase) ? "FR"
                            : requested.Equals("de", StringComparison.OrdinalIgnoreCase) ? "DE"
                            : requested.Equals("zh", StringComparison.OrdinalIgnoreCase) ? "CN"
                            : requested.Equals("ar", StringComparison.OrdinalIgnoreCase) ? "SA" : "US");
                    return requested.ToLowerInvariant() + "-" + regionCode.ToUpperInvariant();
                }
                var parts = requested.Split('-');
                if (parts.Length == 2 && parts[0].Length == 2 && parts[1].Length == 2)
                    return parts[0].ToLowerInvariant() + "-" + parts[1].ToUpperInvariant();
            }
            if (!string.IsNullOrWhiteSpace(countryLocale)) return countryLocale;
            var region = RegionForCountry(country);
            switch (region)
            {
                case "EU_WEST": return "en-GB";
                case "EU_EAST": return "en-GB";
                case "LATAM_USD": return "es-419";
                default: return "en-US";
            }
        }

        public static List<string> LanguagesForRegion(string region)
        {
            switch ((region ?? "").ToUpperInvariant())
            {
                case "BR": return new List<string> { "pt", "en", "es" };
                case "CA": return new List<string> { "en", "fr" };
                case "CL": case "CO": case "MX": case "PE": case "UY": case "LATAM_USD":
                    return new List<string> { "es", "en", "pt" };
                case "PL": return new List<string> { "pl", "en", "de" };
                case "GB": return new List<string> { "en" };
                case "US": return new List<string> { "en", "es" };
                case "EU_WEST": return new List<string> { "en", "de", "fr", "es", "it", "nl", "pt" };
                case "EU_EAST": return new List<string> { "en", "pl", "de", "fr", "es" };
                default: return new List<string> { "en", "es", "fr", "de", "pt", "ar", "hi", "ja", "ko", "zh", "ru", "tr", "vi", "bn", "ur" };
            }
        }

        private static ReceptionistPlanDto CloneForCountry(ReceptionistPlanDto p, string country)
        {
            return new ReceptionistPlanDto
            {
                Id = p.Id, Name = p.Name, Tier = p.Tier, PriceBrl = p.PriceBrl,
                Minutes = p.Minutes, StripePriceId = p.StripePriceId, Interval = p.Interval,
                Country = country, Region = p.Region, Currency = p.Currency,
                Amount = p.Amount, AmountMinor = p.AmountMinor,
                Languages = new List<string>(p.Languages)
            };
        }

        // Plans for a country (default BR for back-compat). Returns clones so
        // per-request Country never mutates the shared catalog.
        public static List<ReceptionistPlanDto> PlansForCountry(string country)
        {
            var region = RegionForCountry(country);
            // Label with the normalized country; only default to BR when no
            // country was supplied at all (back-compat), never for an
            // unrecognized supplied country.
            var c = NormalizeCountry(country)
                ?? (string.IsNullOrWhiteSpace(country) ? "BR" : country.Trim().ToUpperInvariant());
            return Plans.Where(p => p.Region == region)
                        .Select(p => CloneForCountry(p, c)).ToList();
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
            var plan = Plans.FirstOrDefault(p => string.Equals(p.StripePriceId, priceId, StringComparison.Ordinal));
            return plan == null ? null : CloneForCountry(plan, plan.Country);
        }

        private static readonly List<string> GlobalVoiceLocales = new List<string>
        {
            "ar-EG", "ar-SA", "bn-BD", "de-DE", "en-AU", "en-CA", "en-GB", "en-IN", "en-US",
            "es-AR", "es-CL", "es-CO", "es-ES", "es-MX", "es-419", "fr-CA", "fr-FR",
            "hi-IN", "it-IT", "ja-JP", "ko-KR", "nl-NL", "pl-PL", "pt-BR", "pt-PT",
            "ru-RU", "tr-TR", "ur-PK", "vi-VN", "zh-CN", "zh-HK", "zh-TW"
        };

        public static readonly List<ReceptionistVoiceOptionDto> CuratedVoices = new List<ReceptionistVoiceOptionDto>
        {
            new ReceptionistVoiceOptionDto { Id = "Aoede", Name = "Sofia (Aoede) — Warm & Natural", Gender = "female", Style = "warm", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Kore", Name = "Clara (Kore) — Clear & Professional", Gender = "female", Style = "professional", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Leda", Name = "Elena (Leda) — Friendly & Energetic", Gender = "female", Style = "friendly", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Zephyr", Name = "Maya (Zephyr) — Calm & Empathetic", Gender = "female", Style = "calm", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Puck", Name = "Lucas (Puck) — Upbeat & Conversational", Gender = "male", Style = "friendly", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Charon", Name = "Mateo (Charon) — Deep & Confident", Gender = "male", Style = "professional", Languages = new List<string>(GlobalVoiceLocales) },
            new ReceptionistVoiceOptionDto { Id = "Fenrir", Name = "Rafael (Fenrir) — Direct & Steady", Gender = "male", Style = "calm", Languages = new List<string>(GlobalVoiceLocales) }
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
            // Existing, previously verified shared Twilio AI Agent number.
            // Environment configuration remains authoritative when explicitly supplied.
            if (string.IsNullOrWhiteSpace(num)) num = "+16729061431";
            return num.Trim();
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
END

IF OBJECT_ID('dbo.ReceptionistMessages', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ReceptionistMessages (
        MessageSid NVARCHAR(64) NOT NULL PRIMARY KEY,
        TenantId NVARCHAR(64) NULL,
        ToPhone NVARCHAR(64) NULL,
        FromPhone NVARCHAR(64) NULL,
        Channel NVARCHAR(16) NOT NULL DEFAULT 'sms',
        Status NVARCHAR(32) NOT NULL DEFAULT 'queued',
        ErrorCode NVARCHAR(32) NULL,
        CreatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        UpdatedAtUtc DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_ReceptionistMessages_Tenant ON dbo.ReceptionistMessages(TenantId, CreatedAtUtc DESC);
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

        // Resolve the original business line supplied by Twilio as ForwardedFrom.
        // This is stored in the existing ConfigJson column; no tenant-specific DID is provisioned.
        public ReceptionistTenantRecord FindTenantByBusinessPhoneNumber(string phoneNumber)
        {
            var normalized = NormalizeDigits(phoneNumber);
            if (string.IsNullOrWhiteSpace(normalized)) return null;
            EnsureSchema();
            ThrowIfSqlUnavailable();

            if (!_sqlAvailable)
            {
                var matches = _memTenants.Values
                    .Where(t => !string.IsNullOrWhiteSpace(t.Config?.BusinessPhoneNumber)
                        && NormalizeDigits(t.Config.BusinessPhoneNumber) == normalized)
                    .Take(2).ToList();
                return matches.Count == 1 ? matches[0] : null;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                using (var cmd = new SqlCommand(
                    "SELECT * FROM dbo.ReceptionistTenants WHERE ConfigJson IS NOT NULL", conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    using (var r = cmd.ExecuteReader())
                    {
                        ReceptionistTenantRecord match = null;
                        while (r.Read())
                        {
                            var candidate = ReadTenant(r);
                            if (string.IsNullOrWhiteSpace(candidate.Config?.BusinessPhoneNumber)
                                || NormalizeDigits(candidate.Config.BusinessPhoneNumber) != normalized) continue;
                            if (match != null)
                            {
                                Log.Warn("ReceptionistStore: forwarded business number {0} matches multiple tenants; refusing ambiguous routing.", phoneNumber);
                                return null;
                            }
                            match = candidate;
                        }
                        return match;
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
                var matches = _memTenants.Values.Where(t => !string.IsNullOrWhiteSpace(t.TwilioNumber)
                    && NormalizeDigits(t.TwilioNumber) == normalized).Take(2).ToList();
                return matches.Count == 1 ? matches[0] : null;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                // Fast indexed lookup by TwilioNumber (avoids full-table scan and JSON deserialization)
                if (!string.IsNullOrEmpty(raw))
                {
                    using (var cmd = new SqlCommand(
                        "SELECT TOP 2 * FROM dbo.ReceptionistTenants WHERE TwilioNumber = @raw OR TwilioNumber = @plus", conn))
                    {
                        cmd.Parameters.AddWithValue("@raw", raw);
                        cmd.Parameters.AddWithValue("@plus", "+" + normalized);
                        using (var r = cmd.ExecuteReader())
                        {
                            if (!r.Read()) return null;
                            var match = ReadTenant(r);
                            if (r.Read())
                            {
                                Log.Warn("ReceptionistStore: inbound Twilio number {0} is assigned to multiple tenants; refusing ambiguous routing.", raw);
                                return null;
                            }
                            return match;
                        }
                    }
                }

                // Fail closed: never attach an unknown inbound number to the most
                // recently updated tenant. That can expose another business's calls.
                return null;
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

        public static string NormalizeTwilioMessageStatus(string status)
        {
            if (string.IsNullOrWhiteSpace(status)) return null;
            var normalized = status.Trim().ToLowerInvariant();
            return normalized == "accepted" || normalized == "queued" || normalized == "sending"
                || normalized == "sent" || normalized == "delivered" || normalized == "undelivered"
                || normalized == "failed" || normalized == "read"
                ? normalized : null;
        }

        public void SaveOutboundMessage(string tenantId, ReceptionistMessageStatusDto message)
        {
            if (message == null || string.IsNullOrWhiteSpace(message.MessageSid)) return;
            EnsureSchema();
            message.TenantId = tenantId;
            message.Status = NormalizeTwilioMessageStatus(message.Status) ?? "queued";
            message.Channel = string.IsNullOrWhiteSpace(message.Channel) ? "sms" : message.Channel.Trim().ToLowerInvariant();
            if (!_sqlAvailable)
            {
                _memMessages.AddOrUpdate(message.MessageSid, message, (_, existing) =>
                {
                    var terminalStatus = existing.Status == "delivered" || existing.Status == "read"
                        || existing.Status == "failed" || existing.Status == "undelivered";
                    return new ReceptionistMessageStatusDto
                    {
                        MessageSid = message.MessageSid,
                        TenantId = tenantId,
                        ToPhone = message.ToPhone,
                        FromPhone = message.FromPhone,
                        Channel = message.Channel,
                        Status = terminalStatus ? existing.Status : message.Status,
                        ErrorCode = terminalStatus ? existing.ErrorCode : message.ErrorCode
                    };
                });
                return;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                var sql = @"
MERGE dbo.ReceptionistMessages AS target
USING (SELECT @MessageSid AS MessageSid) AS src
ON target.MessageSid = src.MessageSid
WHEN MATCHED THEN UPDATE SET
    TenantId = @TenantId, ToPhone = @ToPhone, FromPhone = @FromPhone, Channel = @Channel,
    Status = CASE WHEN target.Status IN ('delivered','read','failed','undelivered') THEN target.Status ELSE @Status END,
    UpdatedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT (MessageSid, TenantId, ToPhone, FromPhone, Channel, Status)
    VALUES (@MessageSid, @TenantId, @ToPhone, @FromPhone, @Channel, @Status);";
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    cmd.Parameters.AddWithValue("@MessageSid", message.MessageSid);
                    cmd.Parameters.AddWithValue("@TenantId", (object)tenantId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ToPhone", (object)message.ToPhone ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@FromPhone", (object)message.FromPhone ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@Channel", message.Channel);
                    cmd.Parameters.AddWithValue("@Status", message.Status);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public bool UpdateOutboundMessageStatus(string messageSid, string status, string errorCode, string toPhone, string fromPhone)
        {
            var normalized = NormalizeTwilioMessageStatus(status);
            if (string.IsNullOrWhiteSpace(messageSid) || normalized == null) return false;
            EnsureSchema();
            if (!_sqlAvailable)
            {
                _memMessages.AddOrUpdate(messageSid,
                    _ => new ReceptionistMessageStatusDto
                    {
                        MessageSid = messageSid, ToPhone = toPhone, FromPhone = fromPhone,
                        Status = normalized, ErrorCode = errorCode
                    },
                    (_, existing) =>
                    {
                        var keepTerminal = existing.Status == "read" || existing.Status == "failed"
                            || existing.Status == "undelivered"
                            || (existing.Status == "delivered" && normalized != "read");
                        return new ReceptionistMessageStatusDto
                        {
                            MessageSid = messageSid,
                            TenantId = existing.TenantId,
                            ToPhone = string.IsNullOrWhiteSpace(existing.ToPhone) ? toPhone : existing.ToPhone,
                            FromPhone = string.IsNullOrWhiteSpace(existing.FromPhone) ? fromPhone : existing.FromPhone,
                            Channel = existing.Channel,
                            Status = keepTerminal ? existing.Status : normalized,
                            ErrorCode = errorCode ?? existing.ErrorCode
                        };
                    });
                return true;
            }

            using (var conn = new SqlConnection(GetConnectionStringWithTimeout()))
            {
                conn.Open();
                var sql = @"
MERGE dbo.ReceptionistMessages AS target
USING (SELECT @MessageSid AS MessageSid) AS src
ON target.MessageSid = src.MessageSid
WHEN MATCHED THEN UPDATE SET
    Status = CASE
        WHEN target.Status = 'read' THEN 'read'
        WHEN target.Status IN ('failed','undelivered') THEN target.Status
        WHEN target.Status = 'delivered' AND @Status <> 'read' THEN 'delivered'
        ELSE @Status END,
    ErrorCode = @ErrorCode,
    ToPhone = COALESCE(NULLIF(target.ToPhone, ''), @ToPhone),
    FromPhone = COALESCE(NULLIF(target.FromPhone, ''), @FromPhone),
    UpdatedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT (MessageSid, ToPhone, FromPhone, Status, ErrorCode)
    VALUES (@MessageSid, @ToPhone, @FromPhone, @Status, @ErrorCode);";
                using (var cmd = new SqlCommand(sql, conn))
                {
                    cmd.CommandTimeout = SqlCommandTimeoutSeconds;
                    cmd.Parameters.AddWithValue("@MessageSid", messageSid);
                    cmd.Parameters.AddWithValue("@Status", normalized);
                    cmd.Parameters.AddWithValue("@ErrorCode", (object)errorCode ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ToPhone", (object)toPhone ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@FromPhone", (object)fromPhone ?? DBNull.Value);
                    return cmd.ExecuteNonQuery() > 0;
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
