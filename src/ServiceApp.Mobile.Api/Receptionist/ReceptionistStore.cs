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
            Plan("EU_EAST", "starter", "Starter", 100, "price_1UrOLbJfsGTuLiItaH2sdIKc", "eur", 1999L, 19.99m),
            Plan("EU_EAST", "pro", "Pro", 300, "price_1UrOLdJfsGTuLiItiodyFjeZ", "eur", 3999L, 39.99m),
            Plan("EU_EAST", "scale", "Business", 800, "price_1UrOLfJfsGTuLiItba2aijIC", "eur", 7999L, 79.99m),
            Plan("EU_WEST", "starter", "Starter", 100, "price_1UrOLbJfsGTuLiItaH2sdIKc", "eur", 1999L, 19.99m),
            Plan("EU_WEST", "pro", "Pro", 300, "price_1UrOLdJfsGTuLiItiodyFjeZ", "eur", 3999L, 39.99m),
            Plan("EU_WEST", "scale", "Business", 800, "price_1UrOLfJfsGTuLiItba2aijIC", "eur", 7999L, 79.99m),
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
            Plan("WORLD_MID", "starter", "Starter", 100, "price_1UkZ3xJfsGTuLiItE77sT8xt", "usd", 2900L, 29m),
            Plan("WORLD_MID", "pro", "Pro", 300, "price_1UkZ3yJfsGTuLiItEaAopHnH", "usd", 5900L, 59m),
            Plan("WORLD_MID", "scale", "Business", 800, "price_1UkZ3zJfsGTuLiItm0yKapEH", "usd", 11900L, 119m),
            // Verified live country-specific Stripe catalog: 73 existing countries x 3 monthly tiers.
            Plan("AE", "starter", "Starter", 100, "price_1UrMtpJfsGTuLiIt02u8eonV", "aed", 10300L, 103.00m),
            Plan("AE", "pro", "Pro", 300, "price_1UrMtrJfsGTuLiIt7mlqxGsD", "aed", 20900L, 209.00m),
            Plan("AE", "scale", "Business", 800, "price_1UrMttJfsGTuLiItSHaMxRxT", "aed", 42300L, 423.00m),
            Plan("AF", "starter", "Starter", 100, "price_1UrMrvJfsGTuLiItGmCqRscb", "afn", 51900L, 519.00m),
            Plan("AF", "pro", "Pro", 300, "price_1UrMrxJfsGTuLiItqLIcWkFJ", "afn", 105600L, 1056.00m),
            Plan("AF", "scale", "Business", 800, "price_1UrMrzJfsGTuLiItmzetdMxj", "afn", 213000L, 2130.00m),
            Plan("AO", "starter", "Starter", 100, "price_1UrMtdJfsGTuLiItQliIKwCt", "aoa", 710000L, 7100.00m),
            Plan("AO", "pro", "Pro", 300, "price_1UrMtfJfsGTuLiItIlEA4gtK", "aoa", 1440000L, 14400.00m),
            Plan("AO", "scale", "Business", 800, "price_1UrMthJfsGTuLiItnBi6MVky", "aoa", 2910000L, 29100.00m),
            Plan("AR", "starter", "Starter", 100, "price_1UrMsLJfsGTuLiItgWiw5uWV", "ars", 2530000L, 25300.00m),
            Plan("AR", "pro", "Pro", 300, "price_1UrMsNJfsGTuLiItjg0ia5LJ", "ars", 5150000L, 51500.00m),
            Plan("AR", "scale", "Business", 800, "price_1UrMsPJfsGTuLiItRPG15u0P", "ars", 10380000L, 103800.00m),
            Plan("AU", "starter", "Starter", 100, "price_1UrMsYJfsGTuLiIt4KKXO8Jm", "aud", 4800L, 48.00m),
            Plan("AU", "pro", "Pro", 300, "price_1UrMsaJfsGTuLiItgsfZYIjb", "aud", 9500L, 95.00m),
            Plan("AU", "scale", "Business", 800, "price_1UrMscJfsGTuLiItfSUAUxcN", "aud", 19500L, 195.00m),
            Plan("BB", "starter", "Starter", 100, "price_1UrMwrJfsGTuLiItmHCoDC5z", "bbd", 4700L, 47.00m),
            Plan("BB", "pro", "Pro", 300, "price_1UrMwtJfsGTuLiIt642yaIvY", "bbd", 9500L, 95.00m),
            Plan("BB", "scale", "Business", 800, "price_1UrMwvJfsGTuLiItssals5WI", "bbd", 19200L, 192.00m),
            Plan("BD", "starter", "Starter", 100, "price_1UrMsmJfsGTuLiIt4TwEZ0EE", "bdt", 97200L, 972.00m),
            Plan("BD", "pro", "Pro", 300, "price_1UrMsnJfsGTuLiItgWbfYlzA", "bdt", 197600L, 1976.00m),
            Plan("BD", "scale", "Business", 800, "price_1UrMspJfsGTuLiItL6r2rs0Y", "bdt", 398600L, 3986.00m),
            Plan("BH", "starter", "Starter", 100, "price_1UrMueJfsGTuLiItEnPmx5ju", "eur", 2600L, 26.00m),
            Plan("BH", "pro", "Pro", 300, "price_1UrMugJfsGTuLiItMvt60j9f", "eur", 5300L, 53.00m),
            Plan("BH", "scale", "Business", 800, "price_1UrMuiJfsGTuLiItCbk5uJ1D", "eur", 10700L, 107.00m),
            Plan("BN", "starter", "Starter", 100, "price_1UrMxcJfsGTuLiItE20HbDjC", "bnd", 3630L, 36.30m),
            Plan("BN", "pro", "Pro", 300, "price_1UrMxeJfsGTuLiItn9WtnBAl", "bnd", 7380L, 73.80m),
            Plan("BN", "scale", "Business", 800, "price_1UrMxgJfsGTuLiItOcWnVbqR", "bnd", 14880L, 148.80m),
            Plan("BO", "starter", "Starter", 100, "price_1UrMweJfsGTuLiItZ2816ic3", "bob", 14500L, 145.00m),
            Plan("BO", "pro", "Pro", 300, "price_1UrMwgJfsGTuLiItxQIKhxgo", "bob", 29500L, 295.00m),
            Plan("BO", "scale", "Business", 800, "price_1UrMwiJfsGTuLiIto4RUL61d", "bob", 59500L, 595.00m),
            Plan("BS", "starter", "Starter", 100, "price_1UrMurJfsGTuLiItglQOJCRW", "bsd", 2999L, 29.99m),
            Plan("BS", "pro", "Pro", 300, "price_1UrMutJfsGTuLiItQy8nZ0x9", "bsd", 5999L, 59.99m),
            Plan("BS", "scale", "Business", 800, "price_1UrMuvJfsGTuLiItxzvx2SCC", "bsd", 11999L, 119.99m),
            Plan("BT", "starter", "Starter", 100, "price_1UrMxoJfsGTuLiItSx804Sll", "eur", 870L, 8.70m),
            Plan("BT", "pro", "Pro", 300, "price_1UrMxqJfsGTuLiItyuNDEqi4", "eur", 1770L, 17.70m),
            Plan("BT", "scale", "Business", 800, "price_1UrMxrJfsGTuLiItTMY83q93", "eur", 3570L, 35.70m),
            Plan("BY", "starter", "Starter", 100, "price_1UrMveJfsGTuLiItuC3voLEj", "byn", 560000L, 5600.00m),
            Plan("BY", "pro", "Pro", 300, "price_1UrMvfJfsGTuLiItKHmKN4n0", "byn", 1140000L, 11400.00m),
            Plan("BY", "scale", "Business", 800, "price_1UrMvhJfsGTuLiItcWQGKcSb", "byn", 2300000L, 23000.00m),
            Plan("BZ", "starter", "Starter", 100, "price_1UrMvqJfsGTuLiItdXHVYoVJ", "bzd", 340000L, 3400.00m),
            Plan("BZ", "pro", "Pro", 300, "price_1UrMvsJfsGTuLiIteiWYJkOi", "bzd", 700000L, 7000.00m),
            Plan("BZ", "scale", "Business", 800, "price_1UrMvvJfsGTuLiItgsn2SCui", "bzd", 1410000L, 14100.00m),
            Plan("CD", "starter", "Starter", 100, "price_1UrN0wJfsGTuLiItqnvHBiDA", "cdf", 1805000L, 18050.00m),
            Plan("CD", "pro", "Pro", 300, "price_1UrN0xJfsGTuLiItKga9GLhr", "cdf", 3670000L, 36700.00m),
            Plan("CD", "scale", "Business", 800, "price_1UrN0zJfsGTuLiItLH3NOs5S", "cdf", 7400000L, 74000.00m),
            Plan("CF", "starter", "Starter", 100, "price_1UrMycJfsGTuLiItI6DamNTd", "xaf", 5700L, 5700m),
            Plan("CF", "pro", "Pro", 300, "price_1UrMyeJfsGTuLiItZcjLXTin", "xaf", 11600L, 11600m),
            Plan("CF", "scale", "Business", 800, "price_1UrMyhJfsGTuLiItDSknUcO0", "xaf", 23400L, 23400m),
            Plan("CG", "starter", "Starter", 100, "price_1UrN0iJfsGTuLiItr8VLTxmw", "xaf", 6700L, 6700m),
            Plan("CG", "pro", "Pro", 300, "price_1UrN0kJfsGTuLiItwX7lNjew", "xaf", 13600L, 13600m),
            Plan("CG", "scale", "Business", 800, "price_1UrN0mJfsGTuLiIt2tDxNnc8", "xaf", 27400L, 27400m),
            Plan("CI", "starter", "Starter", 100, "price_1UrMzhJfsGTuLiIt9aw4XMT5", "xof", 6700L, 6700m),
            Plan("CI", "pro", "Pro", 300, "price_1UrMzjJfsGTuLiItMS8RgifZ", "xof", 13600L, 13600m),
            Plan("CI", "scale", "Business", 800, "price_1UrMzlJfsGTuLiIt34mZcuC4", "xof", 27400L, 27400m),
            Plan("CM", "starter", "Starter", 100, "price_1UrMzvJfsGTuLiItWgea6bjj", "xaf", 6700L, 6700m),
            Plan("CM", "pro", "Pro", 300, "price_1UrMzxJfsGTuLiItTpmFzVt1", "xaf", 13600L, 13600m),
            Plan("CM", "scale", "Business", 800, "price_1UrMzyJfsGTuLiItXlP0iHL9", "xaf", 27400L, 27400m),
            Plan("CN", "starter", "Starter", 100, "price_1UrMysJfsGTuLiItXqQtDaC6", "cny", 15600L, 156.00m),
            Plan("CN", "pro", "Pro", 300, "price_1UrMytJfsGTuLiIt8l0ARBzv", "cny", 31600L, 316.00m),
            Plan("CN", "scale", "Business", 800, "price_1UrMywJfsGTuLiItXCi5A1pu", "cny", 63800L, 638.00m),
            Plan("CR", "starter", "Starter", 100, "price_1UrN5RJfsGTuLiItjhKUhNcM", "crc", 1500000L, 15000.00m),
            Plan("CR", "pro", "Pro", 300, "price_1UrN5TJfsGTuLiItTqcduveF", "crc", 3000000L, 30000.00m),
            Plan("CR", "scale", "Business", 800, "price_1UrN5VJfsGTuLiItGpicxhNL", "crc", 6000000L, 60000.00m),
            Plan("CV", "starter", "Starter", 100, "price_1UrN4eJfsGTuLiItdQkb1R5d", "eur", 2900L, 29.00m),
            Plan("CV", "pro", "Pro", 300, "price_1UrN4gJfsGTuLiIt5LiQAyBy", "eur", 5900L, 59.00m),
            Plan("CV", "scale", "Business", 800, "price_1UrN4jJfsGTuLiItpnQpnprg", "eur", 11900L, 119.00m),
            Plan("DJ", "starter", "Starter", 100, "price_1UrNCWJfsGTuLiItNj0OaJKY", "eur", 4900L, 49.00m),
            Plan("DJ", "pro", "Pro", 300, "price_1UrNCYJfsGTuLiIttSOexWZw", "eur", 9900L, 99.00m),
            Plan("DJ", "scale", "Business", 800, "price_1UrNCZJfsGTuLiItlufohqMi", "eur", 19900L, 199.00m),
            Plan("DO", "starter", "Starter", 100, "price_1UrN5dJfsGTuLiIt78RhXoEp", "dop", 290000L, 2900.00m),
            Plan("DO", "pro", "Pro", 300, "price_1UrN5fJfsGTuLiIt5YE6SSqH", "dop", 590000L, 5900.00m),
            Plan("DO", "scale", "Business", 800, "price_1UrN5hJfsGTuLiItXgPv9DHA", "dop", 1190000L, 11900.00m),
            Plan("DZ", "starter", "Starter", 100, "price_1UrMs7JfsGTuLiIt3Lx2pg6f", "dzd", 152200L, 1522.00m),
            Plan("DZ", "pro", "Pro", 300, "price_1UrMs9JfsGTuLiItXbtPUEt8", "dzd", 309700L, 3097.00m),
            Plan("DZ", "scale", "Business", 800, "price_1UrMsAJfsGTuLiItQxDM5vNo", "dzd", 624500L, 6245.00m),
            Plan("EG", "starter", "Starter", 100, "price_1UrNCkJfsGTuLiItE4wM93kz", "egp", 150000L, 1500.00m),
            Plan("EG", "pro", "Pro", 300, "price_1UrNCmJfsGTuLiItgKL4jSLr", "egp", 300000L, 3000.00m),
            Plan("EG", "scale", "Business", 800, "price_1UrNCoJfsGTuLiItt4AyPklu", "egp", 600000L, 6000.00m),
            Plan("ET", "starter", "Starter", 100, "price_1UrNGZJfsGTuLiIt9wzbCwOA", "eur", 4900L, 49.00m),
            Plan("ET", "pro", "Pro", 300, "price_1UrNGaJfsGTuLiIt7ggC4ls7", "eur", 9900L, 99.00m),
            Plan("ET", "scale", "Business", 800, "price_1UrNGeJfsGTuLiItTBdaPwCQ", "eur", 19900L, 199.00m),
            Plan("FJ", "starter", "Starter", 100, "price_1UrNGoJfsGTuLiItDQUQzc8x", "eur", 4900L, 49.00m),
            Plan("FJ", "pro", "Pro", 300, "price_1UrNGpJfsGTuLiItT7q1a1aE", "eur", 9900L, 99.00m),
            Plan("FJ", "scale", "Business", 800, "price_1UrNGrJfsGTuLiItbSCVSXhU", "eur", 19900L, 199.00m),
            Plan("FM", "starter", "Starter", 100, "price_1UrPOnJfsGTuLiItE5rDGtEV", "usd", 1990L, 19.90m),
            Plan("FM", "pro", "Pro", 300, "price_1UrPOoJfsGTuLiIt8Ql8Zuia", "usd", 3990L, 39.90m),
            Plan("FM", "scale", "Business", 800, "price_1UrPOqJfsGTuLiItSVYit3F4", "usd", 7990L, 79.90m),
            Plan("GH", "starter", "Starter", 100, "price_1UrNU4JfsGTuLiItCtuiPpMT", "eur", 5000L, 50.00m),
            Plan("GH", "pro", "Pro", 300, "price_1UrNU6JfsGTuLiItohjNAvlC", "eur", 10000L, 100.00m),
            Plan("GH", "scale", "Business", 800, "price_1UrNU8JfsGTuLiItsnAL0DoJ", "eur", 20000L, 200.00m),
            Plan("GM", "starter", "Starter", 100, "price_1UrNUXJfsGTuLiItBE7LDLEa", "gmd", 5000L, 50.00m),
            Plan("GM", "pro", "Pro", 300, "price_1UrNUZJfsGTuLiIt37HkX9cS", "gmd", 10000L, 100.00m),
            Plan("GM", "scale", "Business", 800, "price_1UrNUcJfsGTuLiItBpFiEKa8", "gmd", 20000L, 200.00m),
            Plan("GN", "starter", "Starter", 100, "price_1UrNeOJfsGTuLiIt4Lb1I5zT", "gnf", 50000L, 50000m),
            Plan("GN", "pro", "Pro", 300, "price_1UrNeQJfsGTuLiIt3uMbRpk4", "gnf", 100000L, 100000m),
            Plan("GN", "scale", "Business", 800, "price_1UrNeSJfsGTuLiItOwadumnq", "gnf", 200000L, 200000m),
            Plan("GQ", "starter", "Starter", 100, "price_1UrNgmJfsGTuLiItNI9qAD6Q", "xaf", 30000L, 30000m),
            Plan("GQ", "pro", "Pro", 300, "price_1UrNgnJfsGTuLiIthl7Sqzrj", "xaf", 60000L, 60000m),
            Plan("GQ", "scale", "Business", 800, "price_1UrNgqJfsGTuLiIt0NIl4334", "xaf", 120000L, 120000m),
            Plan("GW", "starter", "Starter", 100, "price_1UrNebJfsGTuLiItJNJsly5g", "xof", 5000L, 5000m),
            Plan("GW", "pro", "Pro", 300, "price_1UrNecJfsGTuLiItCfqEEpF8", "xof", 10000L, 10000m),
            Plan("GW", "scale", "Business", 800, "price_1UrNeeJfsGTuLiItlsFzpALR", "xof", 20000L, 20000m),
            Plan("GY", "starter", "Starter", 100, "price_1UrNgyJfsGTuLiItV1btdlEq", "gyd", 1000000L, 10000.00m),
            Plan("GY", "pro", "Pro", 300, "price_1UrNh0JfsGTuLiItifQ8If80", "gyd", 2000000L, 20000.00m),
            Plan("GY", "scale", "Business", 800, "price_1UrNh2JfsGTuLiItsVUPmT2J", "gyd", 4000000L, 40000.00m),
            Plan("HN", "starter", "Starter", 100, "price_1UrNqWJfsGTuLiIt9valH2XC", "hnl", 50000L, 500.00m),
            Plan("HN", "pro", "Pro", 300, "price_1UrNqYJfsGTuLiItMUn1QAJx", "hnl", 100000L, 1000.00m),
            Plan("HN", "scale", "Business", 800, "price_1UrNqZJfsGTuLiIt5LQPVjR1", "hnl", 200000L, 2000.00m),
            Plan("HT", "starter", "Starter", 100, "price_1UrNqJJfsGTuLiItpOdgdJeg", "htg", 300000L, 3000.00m),
            Plan("HT", "pro", "Pro", 300, "price_1UrNqLJfsGTuLiIt2BCeOZ8G", "htg", 600000L, 6000.00m),
            Plan("HT", "scale", "Business", 800, "price_1UrNqNJfsGTuLiItBDqpV5If", "htg", 1200000L, 12000.00m),
            Plan("HU", "starter", "Starter", 100, "price_1UrOI4JfsGTuLiItNDznCT5v", "huf", 10000L, 100.00m),
            Plan("HU", "pro", "Pro", 300, "price_1UrOI6JfsGTuLiItr8eKH6Ye", "huf", 20000L, 200.00m),
            Plan("HU", "scale", "Business", 800, "price_1UrOI7JfsGTuLiItBMtgSI1x", "huf", 40000L, 400.00m),
            Plan("ID", "starter", "Starter", 100, "price_1UrOKtJfsGTuLiIt6QGvcW26", "idr", 149000L, 1490.00m),
            Plan("ID", "pro", "Pro", 300, "price_1UrOKvJfsGTuLiItbvZoYedJ", "idr", 299000L, 2990.00m),
            Plan("ID", "scale", "Business", 800, "price_1UrOKxJfsGTuLiItXqp2oMpt", "idr", 599000L, 5990.00m),
            Plan("IE", "starter", "Starter", 100, "price_1UrOLbJfsGTuLiItaH2sdIKc", "eur", 1999L, 19.99m),
            Plan("IE", "pro", "Pro", 300, "price_1UrOLdJfsGTuLiItiodyFjeZ", "eur", 3999L, 39.99m),
            Plan("IE", "scale", "Business", 800, "price_1UrOLfJfsGTuLiItba2aijIC", "eur", 7999L, 79.99m),
            Plan("IL", "starter", "Starter", 100, "price_1UrOLmJfsGTuLiItJg8azuQ5", "ils", 7900L, 79.00m),
            Plan("IL", "pro", "Pro", 300, "price_1UrOLoJfsGTuLiItwZRz8wb7", "ils", 15900L, 159.00m),
            Plan("IL", "scale", "Business", 800, "price_1UrOLqJfsGTuLiItBUNtONno", "ils", 31900L, 319.00m),
            Plan("IN", "starter", "Starter", 100, "price_1UrOKhJfsGTuLiItEl0XqSI2", "inr", 99900L, 999.00m),
            Plan("IN", "pro", "Pro", 300, "price_1UrOKjJfsGTuLiIt66xGGOms", "inr", 199900L, 1999.00m),
            Plan("IN", "scale", "Business", 800, "price_1UrOKlJfsGTuLiItPh3x1jl7", "inr", 399900L, 3999.00m),
            Plan("IS", "starter", "Starter", 100, "price_1UrOIGJfsGTuLiIt3qYRNhEy", "isk", 10000L, 100.00m),
            Plan("IS", "pro", "Pro", 300, "price_1UrOIHJfsGTuLiItWkdhHeH0", "isk", 20000L, 200.00m),
            Plan("IS", "scale", "Business", 800, "price_1UrOIJJfsGTuLiItLiXUL5Pa", "isk", 40000L, 400.00m),
            Plan("JM", "starter", "Starter", 100, "price_1UrOMrJfsGTuLiIta32K5EwX", "jmd", 9900L, 99.00m),
            Plan("JM", "pro", "Pro", 300, "price_1UrOMsJfsGTuLiItfzCEtQaR", "jmd", 19900L, 199.00m),
            Plan("JM", "scale", "Business", 800, "price_1UrOMuJfsGTuLiItPlp6fLtY", "jmd", 39900L, 399.00m),
            Plan("JO", "starter", "Starter", 100, "price_1UrOQCJfsGTuLiItx4JGDd1Z", "eur", 999L, 9.99m),
            Plan("JO", "pro", "Pro", 300, "price_1UrOQDJfsGTuLiItJABVsYHn", "eur", 1999L, 19.99m),
            Plan("JO", "scale", "Business", 800, "price_1UrOQFJfsGTuLiIt1GIAsXgb", "eur", 3999L, 39.99m),
            Plan("JP", "starter", "Starter", 100, "price_1UrON1JfsGTuLiItkSBzwjfz", "jpy", 3000L, 3000m),
            Plan("JP", "pro", "Pro", 300, "price_1UrON3JfsGTuLiItTjB401L0", "jpy", 6000L, 6000m),
            Plan("JP", "scale", "Business", 800, "price_1UrON5JfsGTuLiItgovL0BDN", "jpy", 12000L, 12000m),
            Plan("KE", "starter", "Starter", 100, "price_1UrOdyJfsGTuLiItHkQkuWi7", "kes", 200000L, 2000.00m),
            Plan("KE", "pro", "Pro", 300, "price_1UrOdzJfsGTuLiItm0wSkaZm", "kes", 400000L, 4000.00m),
            Plan("KE", "scale", "Business", 800, "price_1UrOe1JfsGTuLiItzDeNPYAn", "kes", 800000L, 8000.00m),
            Plan("KG", "starter", "Starter", 100, "price_1UrOw8JfsGTuLiItT4qkV0T9", "kgs", 199000L, 1990.00m),
            Plan("KG", "pro", "Pro", 300, "price_1UrOwAJfsGTuLiItHVvMecvI", "kgs", 399000L, 3990.00m),
            Plan("KG", "scale", "Business", 800, "price_1UrOwCJfsGTuLiItafC8v4Q8", "kgs", 799000L, 7990.00m),
            Plan("KM", "starter", "Starter", 100, "price_1UrN4SJfsGTuLiItc1WINBET", "eur", 2900L, 29.00m),
            Plan("KM", "pro", "Pro", 300, "price_1UrN4UJfsGTuLiItjCWIof1C", "eur", 5900L, 59.00m),
            Plan("KM", "scale", "Business", 800, "price_1UrN4VJfsGTuLiIt52mo7laU", "eur", 11900L, 119.00m),
            Plan("KW", "starter", "Starter", 100, "price_1UrOeAJfsGTuLiItiGXCiDco", "eur", 999L, 9.99m),
            Plan("KW", "pro", "Pro", 300, "price_1UrOeBJfsGTuLiItkOMeP5U2", "eur", 1999L, 19.99m),
            Plan("KW", "scale", "Business", 800, "price_1UrOeDJfsGTuLiItq4Y3gAdY", "eur", 3999L, 39.99m),
            Plan("KZ", "starter", "Starter", 100, "price_1UrOQNJfsGTuLiItNJBFSSXf", "kzt", 990000L, 9900.00m),
            Plan("KZ", "pro", "Pro", 300, "price_1UrOQPJfsGTuLiItCE8K6RaO", "kzt", 1990000L, 19900.00m),
            Plan("KZ", "scale", "Business", 800, "price_1UrOQQJfsGTuLiItUb5DYOGw", "kzt", 3990000L, 39900.00m),
            Plan("LA", "starter", "Starter", 100, "price_1UrOwLJfsGTuLiItlNwHBnUa", "lak", 199000L, 1990.00m),
            Plan("LA", "pro", "Pro", 300, "price_1UrOwMJfsGTuLiItxBp9wJHB", "lak", 399000L, 3990.00m),
            Plan("LA", "scale", "Business", 800, "price_1UrOwOJfsGTuLiItV1x5erTu", "lak", 799000L, 7990.00m),
            Plan("LB", "starter", "Starter", 100, "price_1UrOy6JfsGTuLiItKBPvwcCm", "lbp", 199000000L, 1990000.00m),
            Plan("LB", "pro", "Pro", 300, "price_1UrOy7JfsGTuLiItPr6qwy2j", "lbp", 399000000L, 3990000.00m),
            Plan("LB", "scale", "Business", 800, "price_1UrOy9JfsGTuLiItjvWhpz3c", "lbp", 799000000L, 7990000.00m),
            Plan("LR", "starter", "Starter", 100, "price_1UrP7nJfsGTuLiItaIx2zfAK", "eur", 1990L, 19.90m),
            Plan("LR", "pro", "Pro", 300, "price_1UrP7pJfsGTuLiItRG2QL4DM", "eur", 3990L, 39.90m),
            Plan("LR", "scale", "Business", 800, "price_1UrP7rJfsGTuLiItCmBj7JgA", "eur", 7990L, 79.90m),
            Plan("LS", "starter", "Starter", 100, "price_1UrOyJJfsGTuLiItZPJSp1tq", "lsl", 19900L, 199.00m),
            Plan("LS", "pro", "Pro", 300, "price_1UrOyLJfsGTuLiItjamGvw4p", "lsl", 39900L, 399.00m),
            Plan("LS", "scale", "Business", 800, "price_1UrOyMJfsGTuLiItVHwbMpEg", "lsl", 79900L, 799.00m),
            Plan("LY", "starter", "Starter", 100, "price_1UrP80JfsGTuLiItt2ggiNMR", "eur", 1990L, 19.90m),
            Plan("LY", "pro", "Pro", 300, "price_1UrP82JfsGTuLiIt0EpbouKB", "eur", 3990L, 39.90m),
            Plan("LY", "scale", "Business", 800, "price_1UrP84JfsGTuLiIt3Vxhv81V", "eur", 7990L, 79.90m),
            Plan("MA", "starter", "Starter", 100, "price_1UrPPEJfsGTuLiItOk1d6GVg", "mad", 19900L, 199.00m),
            Plan("MA", "pro", "Pro", 300, "price_1UrPPGJfsGTuLiItRmukrLkA", "mad", 39900L, 399.00m),
            Plan("MA", "scale", "Business", 800, "price_1UrPPJJfsGTuLiItkPTFvmQC", "mad", 79900L, 799.00m),
            Plan("MG", "starter", "Starter", 100, "price_1UrPBKJfsGTuLiItXftuMAnP", "mga", 19900L, 19900m),
            Plan("MG", "pro", "Pro", 300, "price_1UrPBNJfsGTuLiItEQRcpyWa", "mga", 39900L, 39900m),
            Plan("MG", "scale", "Business", 800, "price_1UrPBOJfsGTuLiItjwNjLK81", "mga", 79900L, 79900m),
            Plan("MH", "starter", "Starter", 100, "price_1UrPO8JfsGTuLiItnsbOC3Wn", "usd", 1990L, 19.90m),
            Plan("MH", "pro", "Pro", 300, "price_1UrPOAJfsGTuLiItCrOchJhy", "usd", 3990L, 39.90m),
            Plan("MH", "scale", "Business", 800, "price_1UrPOCJfsGTuLiItGduJsEcz", "usd", 7990L, 79.90m),
            Plan("ML", "starter", "Starter", 100, "price_1UrPCHJfsGTuLiItZS48Y8yT", "xof", 9900L, 9900m),
            Plan("ML", "pro", "Pro", 300, "price_1UrPCJJfsGTuLiItwzEKPwZ8", "xof", 19900L, 19900m),
            Plan("ML", "scale", "Business", 800, "price_1UrPCLJfsGTuLiIt8vWD6N0S", "xof", 39900L, 39900m),
            Plan("MM", "starter", "Starter", 100, "price_1UrPPeJfsGTuLiItfrTuaj8f", "mmk", 4200000L, 42000.00m),
            Plan("MM", "pro", "Pro", 300, "price_1UrPPgJfsGTuLiItjRgtWMTq", "mmk", 8400000L, 84000.00m),
            Plan("MM", "scale", "Business", 800, "price_1UrPPjJfsGTuLiIt8EseUSpQ", "mmk", 16800000L, 168000.00m),
            Plan("MN", "starter", "Starter", 100, "price_1UrPP1JfsGTuLiItnFS2lzd6", "mnt", 6900000L, 69000.00m),
            Plan("MN", "pro", "Pro", 300, "price_1UrPP3JfsGTuLiItjDjd56Wo", "mnt", 13900000L, 139000.00m),
            Plan("MN", "scale", "Business", 800, "price_1UrPP5JfsGTuLiItmSvGGOVP", "mnt", 27900000L, 279000.00m),
            Plan("MR", "starter", "Starter", 100, "price_1UrPOLJfsGTuLiIthZLrYQOf", "eur", 1990L, 19.90m),
            Plan("MR", "pro", "Pro", 300, "price_1UrPONJfsGTuLiItZaX62WZz", "eur", 3990L, 39.90m),
            Plan("MR", "scale", "Business", 800, "price_1UrPOOJfsGTuLiItWWxcBZEj", "eur", 7990L, 79.90m),
            Plan("MU", "starter", "Starter", 100, "price_1UrPObJfsGTuLiIt7jwCLNm7", "mur", 91540L, 915.40m),
            Plan("MU", "pro", "Pro", 300, "price_1UrPOcJfsGTuLiItgLnMFekJ", "mur", 183540L, 1835.40m),
            Plan("MU", "scale", "Business", 800, "price_1UrPOeJfsGTuLiItk5TMLwZJ", "mur", 367540L, 3675.40m),
            Plan("MV", "starter", "Starter", 100, "price_1UrPC3JfsGTuLiItabTG9w3s", "mvr", 1990000L, 19900.00m),
            Plan("MV", "pro", "Pro", 300, "price_1UrPC5JfsGTuLiItwGa7C2H4", "mvr", 3990000L, 39900.00m),
            Plan("MV", "scale", "Business", 800, "price_1UrPC7JfsGTuLiItpilF9A4F", "mvr", 7990000L, 79900.00m),
            Plan("MW", "starter", "Starter", 100, "price_1UrPBYJfsGTuLiItxzWIzej6", "mwk", 1990000L, 19900.00m),
            Plan("MW", "pro", "Pro", 300, "price_1UrPBaJfsGTuLiItnEa3GsLa", "mwk", 3990000L, 39900.00m),
            Plan("MW", "scale", "Business", 800, "price_1UrPBbJfsGTuLiItRNe7ReHO", "mwk", 7990000L, 79900.00m),
            Plan("MY", "starter", "Starter", 100, "price_1UrPBpJfsGTuLiItoPO7sQOv", "myr", 9900L, 99.00m),
            Plan("MY", "pro", "Pro", 300, "price_1UrPBrJfsGTuLiIthstmvlXq", "myr", 19900L, 199.00m),
            Plan("MY", "scale", "Business", 800, "price_1UrPBtJfsGTuLiItiqI9qw8j", "myr", 39900L, 399.00m),
            Plan("MZ", "starter", "Starter", 100, "price_1UrPPUJfsGTuLiItV1ykrAU9", "mzn", 130000L, 1300.00m),
            Plan("MZ", "pro", "Pro", 300, "price_1UrPPVJfsGTuLiItyqpK2qYn", "mzn", 260000L, 2600.00m),
            Plan("MZ", "scale", "Business", 800, "price_1UrPPXJfsGTuLiItw3qKq4lu", "mzn", 520000L, 5200.00m),
            Plan("NA", "starter", "Starter", 100, "price_1UrPPuJfsGTuLiItF2TP1hkc", "nad", 35900L, 359.00m),
            Plan("NA", "pro", "Pro", 300, "price_1UrPPwJfsGTuLiItGQyU8AaW", "nad", 71900L, 719.00m),
            Plan("NA", "scale", "Business", 800, "price_1UrPPyJfsGTuLiItN8ujww6Y", "nad", 143900L, 1439.00m),
            Plan("NI", "starter", "Starter", 100, "price_1UrPU1JfsGTuLiItOSvyY3k2", "nio", 73000L, 730.00m),
            Plan("NI", "pro", "Pro", 300, "price_1UrPU2JfsGTuLiItLBXRqfXC", "nio", 146000L, 1460.00m),
            Plan("NI", "scale", "Business", 800, "price_1UrPU4JfsGTuLiItX7TR1mLA", "nio", 292000L, 2920.00m),
            Plan("NP", "starter", "Starter", 100, "price_1UrPT5JfsGTuLiItXVndgEKz", "npr", 1990L, 19.90m),
            Plan("NP", "pro", "Pro", 300, "price_1UrPT7JfsGTuLiItW2LWWATH", "npr", 3990L, 39.90m),
            Plan("NP", "scale", "Business", 800, "price_1UrPT9JfsGTuLiItVawtiVzd", "npr", 7990L, 79.90m),
            Plan("NR", "starter", "Starter", 100, "price_1UrPQ7JfsGTuLiItzyJTGwhj", "aud", 2990L, 29.90m),
            Plan("NR", "pro", "Pro", 300, "price_1UrPQ9JfsGTuLiItfUvmmMKb", "aud", 5990L, 59.90m),
            Plan("NR", "scale", "Business", 800, "price_1UrPQBJfsGTuLiIt3YA2ZShZ", "aud", 11990L, 119.90m),
            Plan("NZ", "starter", "Starter", 100, "price_1UrPTHJfsGTuLiItwP8h0CvA", "nzd", 2990L, 29.90m),
            Plan("NZ", "pro", "Pro", 300, "price_1UrPTJJfsGTuLiItq6SCUEHE", "nzd", 5990L, 59.90m),
            Plan("NZ", "scale", "Business", 800, "price_1UrPTLJfsGTuLiItjNvKufbK", "nzd", 11990L, 119.90m),
            // Additional 41 complete country catalogs; every live monthly Price and Product was re-verified on 2026-12-28.
            Plan("AG", "starter", "Starter", 100, "price_1UrQ0eJfsGTuLiItBFj0enWD", "xcd", 1990L, 19.90m),
            Plan("AG", "pro", "Pro", 300, "price_1UrQ0gJfsGTuLiIt9brIzZB3", "xcd", 3990L, 39.90m),
            Plan("AG", "scale", "Business", 800, "price_1UrQ0jJfsGTuLiItTRIQuua9", "xcd", 7990L, 79.90m),
            Plan("BJ", "starter", "Starter", 100, "price_1UrQ1BJfsGTuLiItGqdpKjFG", "xof", 13000L, 13000m),
            Plan("BJ", "pro", "Pro", 300, "price_1UrQ1CJfsGTuLiIt4DW5fkob", "xof", 26000L, 26000m),
            Plan("BJ", "scale", "Business", 800, "price_1UrQ1EJfsGTuLiIt16vzoKlj", "xof", 52000L, 52000m),
            Plan("BW", "starter", "Starter", 100, "price_1UrQ1fJfsGTuLiItcXoZgwZ8", "bwp", 19900L, 199.00m),
            Plan("BW", "pro", "Pro", 300, "price_1UrQ1gJfsGTuLiItxqfEJ33y", "bwp", 39900L, 399.00m),
            Plan("BW", "scale", "Business", 800, "price_1UrQ1iJfsGTuLiIt0CunLezD", "bwp", 79900L, 799.00m),
            Plan("KR", "starter", "Starter", 100, "price_1UrPiZJfsGTuLiItdp9xoHKV", "krw", 26900L, 26900m),
            Plan("KR", "pro", "Pro", 300, "price_1UrPibJfsGTuLiItF0g2ePgQ", "krw", 53900L, 53900m),
            Plan("KR", "scale", "Business", 800, "price_1UrPicJfsGTuLiItWJYY3ipz", "krw", 107900L, 107900m),
            Plan("LK", "starter", "Starter", 100, "price_1UrPjTJfsGTuLiIt6xyZ2v7t", "lkr", 599000L, 5990.00m),
            Plan("LK", "pro", "Pro", 300, "price_1UrPjVJfsGTuLiItx5i2Kqi2", "lkr", 1199000L, 11990.00m),
            Plan("LK", "scale", "Business", 800, "price_1UrPjXJfsGTuLiIt2d3caiYH", "lkr", 2399000L, 23990.00m),
            Plan("NE", "starter", "Starter", 100, "price_1UrPUCJfsGTuLiItakV1Dlq9", "xof", 13000L, 13000m),
            Plan("NE", "pro", "Pro", 300, "price_1UrPUDJfsGTuLiItBKw8EzHs", "xof", 26000L, 26000m),
            Plan("NE", "scale", "Business", 800, "price_1UrPUFJfsGTuLiItJUlusiFy", "xof", 52000L, 52000m),
            Plan("NG", "starter", "Starter", 100, "price_1UrPUsJfsGTuLiIt3L77urEB", "ngn", 3000000L, 30000.00m),
            Plan("NG", "pro", "Pro", 300, "price_1UrPUuJfsGTuLiItVgh09ESJ", "ngn", 6000000L, 60000.00m),
            Plan("NG", "scale", "Business", 800, "price_1UrPUwJfsGTuLiItTeiT7tgC", "ngn", 12000000L, 120000.00m),
            Plan("OM", "starter", "Starter", 100, "price_1UrPV4JfsGTuLiItgX2Fy834", "eur", 1990L, 19.90m),
            Plan("OM", "pro", "Pro", 300, "price_1UrPV6JfsGTuLiItfHGKnvUi", "eur", 3990L, 39.90m),
            Plan("OM", "scale", "Business", 800, "price_1UrPV8JfsGTuLiItEJmQFhJS", "eur", 7990L, 79.90m),
            Plan("PA", "starter", "Starter", 100, "price_1UrPXvJfsGTuLiItn787fBXu", "usd", 1990L, 19.90m),
            Plan("PA", "pro", "Pro", 300, "price_1UrPXxJfsGTuLiIt4QTMIakk", "usd", 3990L, 39.90m),
            Plan("PA", "scale", "Business", 800, "price_1UrPXyJfsGTuLiItVmTLbJo5", "usd", 7990L, 79.90m),
            Plan("PG", "starter", "Starter", 100, "price_1UrPYaJfsGTuLiItpXx55jb7", "pgk", 6900L, 69.00m),
            Plan("PG", "pro", "Pro", 300, "price_1UrPYbJfsGTuLiItExTcN9cn", "pgk", 13900L, 139.00m),
            Plan("PG", "scale", "Business", 800, "price_1UrPYdJfsGTuLiItu2mwGCYP", "pgk", 27900L, 279.00m),
            Plan("PH", "starter", "Starter", 100, "price_1UrPZWJfsGTuLiItYowVLlbW", "php", 99900L, 999.00m),
            Plan("PH", "pro", "Pro", 300, "price_1UrPZYJfsGTuLiIt6HvyG3NP", "php", 199900L, 1999.00m),
            Plan("PH", "scale", "Business", 800, "price_1UrPZaJfsGTuLiIt4juDVQkA", "php", 399900L, 3999.00m),
            Plan("PK", "starter", "Starter", 100, "price_1UrPVXJfsGTuLiItrXLp65pm", "pkr", 599000L, 5990.00m),
            Plan("PK", "pro", "Pro", 300, "price_1UrPVZJfsGTuLiIts9dxT4VO", "pkr", 1199000L, 11990.00m),
            Plan("PK", "scale", "Business", 800, "price_1UrPVaJfsGTuLiItGweXHETY", "pkr", 2399000L, 23990.00m),
            Plan("PW", "starter", "Starter", 100, "price_1UrPXkJfsGTuLiItREmhQu9U", "usd", 1990L, 19.90m),
            Plan("PW", "pro", "Pro", 300, "price_1UrPXmJfsGTuLiItIJnM3oXt", "usd", 3990L, 39.90m),
            Plan("PW", "scale", "Business", 800, "price_1UrPXnJfsGTuLiItO2ZMl1ez", "usd", 7990L, 79.90m),
            Plan("PY", "starter", "Starter", 100, "price_1UrPYnJfsGTuLiItUViyjem4", "pyg", 165000L, 165000m),
            Plan("PY", "pro", "Pro", 300, "price_1UrPYpJfsGTuLiItofCNB8hF", "pyg", 329000L, 329000m),
            Plan("PY", "scale", "Business", 800, "price_1UrPYrJfsGTuLiIteOEFKZ5R", "pyg", 659000L, 659000m),
            Plan("QA", "starter", "Starter", 100, "price_1UrPZiJfsGTuLiIt6eU1DVbP", "qar", 6900L, 69.00m),
            Plan("QA", "pro", "Pro", 300, "price_1UrPZkJfsGTuLiItB3tgHi6I", "qar", 13900L, 139.00m),
            Plan("QA", "scale", "Business", 800, "price_1UrPZlJfsGTuLiItfodTKzG5", "qar", 27900L, 279.00m),
            Plan("SA", "starter", "Starter", 100, "price_1UrPerJfsGTuLiItC9ocnliZ", "sar", 7490L, 74.90m),
            Plan("SA", "pro", "Pro", 300, "price_1UrPesJfsGTuLiItpULzjYE6", "sar", 14990L, 149.90m),
            Plan("SA", "scale", "Business", 800, "price_1UrPeuJfsGTuLiItOgimYVBr", "sar", 29990L, 299.90m),
            Plan("SB", "starter", "Starter", 100, "price_1UrPhTJfsGTuLiItVH4WCRzi", "sbd", 16900L, 169.00m),
            Plan("SB", "pro", "Pro", 300, "price_1UrPhVJfsGTuLiItcoVgjO51", "sbd", 33900L, 339.00m),
            Plan("SB", "scale", "Business", 800, "price_1UrPhXJfsGTuLiItAT4sV93C", "sbd", 67900L, 679.00m),
            Plan("SC", "starter", "Starter", 100, "price_1UrPfmJfsGTuLiItxNs2U4MV", "scr", 2990L, 29.90m),
            Plan("SC", "pro", "Pro", 300, "price_1UrPfoJfsGTuLiIt4nawyVDu", "scr", 5990L, 59.90m),
            Plan("SC", "scale", "Business", 800, "price_1UrPfpJfsGTuLiItklHyXbva", "scr", 11990L, 119.90m),
            Plan("SD", "starter", "Starter", 100, "price_1UrPjwJfsGTuLiIthy9rhrVa", "eur", 1990L, 19.90m),
            Plan("SD", "pro", "Pro", 300, "price_1UrPjxJfsGTuLiItgRgOlkhX", "eur", 3990L, 39.90m),
            Plan("SD", "scale", "Business", 800, "price_1UrPjzJfsGTuLiItPFPpaOw5", "eur", 7990L, 79.90m),
            Plan("SG", "starter", "Starter", 100, "price_1UrPgeJfsGTuLiIt67ybRiTZ", "sgd", 2690L, 26.90m),
            Plan("SG", "pro", "Pro", 300, "price_1UrPggJfsGTuLiItRpZH6RWy", "sgd", 5390L, 53.90m),
            Plan("SG", "scale", "Business", 800, "price_1UrPghJfsGTuLiIteOk3miWT", "sgd", 10790L, 107.90m),
            Plan("SL", "starter", "Starter", 100, "price_1UrPgTJfsGTuLiItC9K8l1Iz", "sle", 45000L, 450.00m),
            Plan("SL", "pro", "Pro", 300, "price_1UrPgUJfsGTuLiIty0Ie6xlA", "sle", 90000L, 900.00m),
            Plan("SL", "scale", "Business", 800, "price_1UrPgWJfsGTuLiItqNsb2Xgz", "sle", 180000L, 1800.00m),
            Plan("SN", "starter", "Starter", 100, "price_1UrPfZJfsGTuLiItRjIj1gK6", "xof", 13000L, 13000m),
            Plan("SN", "pro", "Pro", 300, "price_1UrPfbJfsGTuLiItSsURl6PP", "xof", 26000L, 26000m),
            Plan("SN", "scale", "Business", 800, "price_1UrPfdJfsGTuLiItQ7eYPH1U", "xof", 52000L, 52000m),
            Plan("SO", "starter", "Starter", 100, "price_1UrPhfJfsGTuLiItF6wqHt1g", "sos", 113000L, 1130.00m),
            Plan("SO", "pro", "Pro", 300, "price_1UrPhhJfsGTuLiIt5yxWjFgP", "sos", 226000L, 2260.00m),
            Plan("SO", "scale", "Business", 800, "price_1UrPhjJfsGTuLiItE95WytTX", "sos", 453000L, 4530.00m),
            Plan("SR", "starter", "Starter", 100, "price_1UrPqCJfsGTuLiIt19aDotpe", "srd", 69000L, 690.00m),
            Plan("SR", "pro", "Pro", 300, "price_1UrPqEJfsGTuLiItAsfjrk5b", "srd", 139000L, 1390.00m),
            Plan("SR", "scale", "Business", 800, "price_1UrPqGJfsGTuLiItXR0TacYP", "srd", 279000L, 2790.00m),
            Plan("SS", "starter", "Starter", 100, "price_1UrPjGJfsGTuLiItpZeg6kxt", "eur", 1990L, 19.90m),
            Plan("SS", "pro", "Pro", 300, "price_1UrPjJJfsGTuLiItkbq5ZJzh", "eur", 3990L, 39.90m),
            Plan("SS", "scale", "Business", 800, "price_1UrPjLJfsGTuLiItUwaKxwBK", "eur", 7990L, 79.90m),
            Plan("ST", "starter", "Starter", 100, "price_1UrPefJfsGTuLiItAmF7efEk", "eur", 1990L, 19.90m),
            Plan("ST", "pro", "Pro", 300, "price_1UrPehJfsGTuLiItg6K7BRW5", "eur", 3990L, 39.90m),
            Plan("ST", "scale", "Business", 800, "price_1UrPejJfsGTuLiItqkxcyeop", "eur", 7990L, 79.90m),
            Plan("SY", "starter", "Starter", 100, "price_1UrPqPJfsGTuLiItG1b4k6E1", "eur", 1990L, 19.90m),
            Plan("SY", "pro", "Pro", 300, "price_1UrPqRJfsGTuLiIt5edBI9DR", "eur", 3990L, 39.90m),
            Plan("SY", "scale", "Business", 800, "price_1UrPqSJfsGTuLiItBSijF8Tp", "eur", 7990L, 79.90m),
            Plan("TG", "starter", "Starter", 100, "price_1UrPrqJfsGTuLiIt73DaxXyB", "xof", 13000L, 13000m),
            Plan("TG", "pro", "Pro", 300, "price_1UrPrsJfsGTuLiItd1il3ovv", "xof", 26000L, 26000m),
            Plan("TG", "scale", "Business", 800, "price_1UrPrtJfsGTuLiItU9WkgMyf", "xof", 52000L, 52000m),
            Plan("TH", "starter", "Starter", 100, "price_1UrPrNJfsGTuLiItSPs39wn4", "thb", 69000L, 690.00m),
            Plan("TH", "pro", "Pro", 300, "price_1UrPrOJfsGTuLiItw8vtV3XF", "thb", 139000L, 1390.00m),
            Plan("TH", "scale", "Business", 800, "price_1UrPrQJfsGTuLiItxXOZNL6w", "thb", 279000L, 2790.00m),
            Plan("TJ", "starter", "Starter", 100, "price_1UrPqtJfsGTuLiItrpZ36Pww", "tjs", 19900L, 199.00m),
            Plan("TJ", "pro", "Pro", 300, "price_1UrPqvJfsGTuLiIttZpOH1tQ", "tjs", 39900L, 399.00m),
            Plan("TJ", "scale", "Business", 800, "price_1UrPqxJfsGTuLiIt519xpKSH", "tjs", 79900L, 799.00m),
            Plan("TL", "starter", "Starter", 100, "price_1UrPrdJfsGTuLiItOC9t9wbP", "usd", 1990L, 19.90m),
            Plan("TL", "pro", "Pro", 300, "price_1UrPrgJfsGTuLiIto5Ew3B07", "usd", 3990L, 39.90m),
            Plan("TL", "scale", "Business", 800, "price_1UrPriJfsGTuLiItuvEFHBNL", "usd", 7990L, 79.90m),
            Plan("TM", "starter", "Starter", 100, "price_1UrPscJfsGTuLiItdinZQNWj", "eur", 1990L, 19.90m),
            Plan("TM", "pro", "Pro", 300, "price_1UrPseJfsGTuLiItcr4Hg0eD", "eur", 3990L, 39.90m),
            Plan("TM", "scale", "Business", 800, "price_1UrPsfJfsGTuLiItk19ZIIVC", "eur", 7990L, 79.90m),
            Plan("TN", "starter", "Starter", 100, "price_1UrPsKJfsGTuLiIt3UExLeyv", "eur", 1990L, 19.90m),
            Plan("TN", "pro", "Pro", 300, "price_1UrPsMJfsGTuLiItIKjGZ4zS", "eur", 3990L, 39.90m),
            Plan("TN", "scale", "Business", 800, "price_1UrPsOJfsGTuLiItR8jclwVO", "eur", 7990L, 79.90m),
            Plan("TT", "starter", "Starter", 100, "price_1UrPs8JfsGTuLiItAQVCzLGl", "ttd", 13000L, 130.00m),
            Plan("TT", "pro", "Pro", 300, "price_1UrPsAJfsGTuLiItqSjHEdIp", "ttd", 26000L, 260.00m),
            Plan("TT", "scale", "Business", 800, "price_1UrPsBJfsGTuLiIt7FGj9kvw", "ttd", 52000L, 520.00m),
            Plan("TV", "starter", "Starter", 100, "price_1UrPsnJfsGTuLiItDD1GtjRW", "aud", 2990L, 29.90m),
            Plan("TV", "pro", "Pro", 300, "price_1UrPspJfsGTuLiItk9MlKCJH", "aud", 5990L, 59.90m),
            Plan("TV", "scale", "Business", 800, "price_1UrPsrJfsGTuLiIttkGAmJjc", "aud", 11990L, 119.90m),
            Plan("TW", "starter", "Starter", 100, "price_1UrPqhJfsGTuLiItxLAMrZnR", "twd", 69000L, 690.00m),
            Plan("TW", "pro", "Pro", 300, "price_1UrPqiJfsGTuLiIt6Tl0Dqty", "twd", 139000L, 1390.00m),
            Plan("TW", "scale", "Business", 800, "price_1UrPqkJfsGTuLiItEFA1ZEZE", "twd", 279000L, 2790.00m),
            Plan("TZ", "starter", "Starter", 100, "price_1UrPrAJfsGTuLiIt6le6OkC2", "tzs", 5000000L, 50000.00m),
            Plan("TZ", "pro", "Pro", 300, "price_1UrPrCJfsGTuLiItt4xIU3jq", "tzs", 10000000L, 100000.00m),
            Plan("TZ", "scale", "Business", 800, "price_1UrPrEJfsGTuLiItfp0kkSBL", "tzs", 20000000L, 200000.00m),
            Plan("UG", "starter", "Starter", 100, "price_1UrPt5JfsGTuLiItP0gh5tfo", "ugx", 69000L, 69000m),
            Plan("UG", "pro", "Pro", 300, "price_1UrPt7JfsGTuLiItjCiVw2Id", "ugx", 139000L, 139000m),
            Plan("UG", "scale", "Business", 800, "price_1UrPt9JfsGTuLiIt5mRZMrEZ", "ugx", 279000L, 279000m),
            Plan("VC", "starter", "Starter", 100, "price_1UrPdlJfsGTuLiItbEb86PDr", "xcd", 5300L, 53.00m),
            Plan("VC", "pro", "Pro", 300, "price_1UrPdnJfsGTuLiItnb0BVGIE", "xcd", 10600L, 106.00m),
            Plan("VC", "scale", "Business", 800, "price_1UrPdoJfsGTuLiIt4ZytvJy3", "xcd", 21200L, 212.00m),
            Plan("WS", "starter", "Starter", 100, "price_1UrPdxJfsGTuLiItGYv31NUH", "wst", 5300L, 53.00m),
            Plan("WS", "pro", "Pro", 300, "price_1UrPdzJfsGTuLiItInWDHLuy", "wst", 10600L, 106.00m),
            Plan("WS", "scale", "Business", 800, "price_1UrPe1JfsGTuLiItGWnxyJMQ", "wst", 21200L, 212.00m),
            Plan("ZA", "starter", "Starter", 100, "price_1UrPiOJfsGTuLiItf7j6JDHU", "zar", 35900L, 359.00m),
            Plan("ZA", "pro", "Pro", 300, "price_1UrPiPJfsGTuLiItMa3O5FMn", "zar", 71900L, 719.00m),
            Plan("ZA", "scale", "Business", 800, "price_1UrPiRJfsGTuLiIt5CWmVo9D", "zar", 143900L, 1439.00m),
        };

        // Countries with an explicit country-level catalog use their own prices.
        private static readonly HashSet<string> CountrySpecificRegions = new HashSet<string>(
            Plans.Where(p => p.Region != null && p.Region.Length == 2).Select(p => p.Region),
            StringComparer.OrdinalIgnoreCase);

        // Country -> pricing region. An active country-specific Stripe catalog
        // takes precedence; EU and LATAM/USD are compatibility fallbacks only
        // for countries without their own country-level prices.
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
                { "ATG", "AG" },
                { "BEN", "BJ" },
                { "BWA", "BW" },
                { "KOR", "KR" },
                { "LKA", "LK" },
                { "NER", "NE" },
                { "NGA", "NG" },
                { "OMN", "OM" },
                { "PAN", "PA" },
                { "PNG", "PG" },
                { "PHL", "PH" },
                { "PAK", "PK" },
                { "PLW", "PW" },
                { "QAT", "QA" },
                { "SAU", "SA" },
                { "SLB", "SB" },
                { "SYC", "SC" },
                { "SDN", "SD" },
                { "SGP", "SG" },
                { "SLE", "SL" },
                { "SEN", "SN" },
                { "SOM", "SO" },
                { "SUR", "SR" },
                { "SSD", "SS" },
                { "STP", "ST" },
                { "SYR", "SY" },
                { "TGO", "TG" },
                { "THA", "TH" },
                { "TJK", "TJ" },
                { "TLS", "TL" },
                { "TKM", "TM" },
                { "TUN", "TN" },
                { "TUV", "TV" },
                { "TWN", "TW" },
                { "TZA", "TZ" },
                { "UGA", "UG" },
                { "VCT", "VC" },
                { "WSM", "WS" },
                { "ZAF", "ZA" },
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
            if (SpecificRegions.Contains(c) || CountrySpecificRegions.Contains(c)) return c;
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
            // Prefer a country-level plan when a fallback shares its Price ID.
            var plan = Plans.FirstOrDefault(p => p.Country != null
                && string.Equals(p.StripePriceId, priceId, StringComparison.Ordinal))
                ?? Plans.FirstOrDefault(p => string.Equals(p.StripePriceId, priceId, StringComparison.Ordinal));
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
