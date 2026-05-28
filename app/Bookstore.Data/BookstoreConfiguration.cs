using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;

namespace Bookstore.Data
{
    /// <summary>
    /// Static configuration helper for the Data layer.
    /// Migrated from System.Configuration.ConfigurationManager (EF6 / .NET Framework)
    /// to Microsoft.Extensions.Configuration (EF Core / .NET 8).
    /// Call BookstoreConfiguration.Initialize(configuration) once at application
    /// startup (in Program.cs) before any other code accesses settings.
    /// </summary>
    public sealed class BookstoreConfiguration
    {
        private static readonly Lazy<BookstoreConfiguration> Lazy =
            new Lazy<BookstoreConfiguration>(() => new BookstoreConfiguration());

        private static BookstoreConfiguration Instance => Lazy.Value;

        private readonly Dictionary<string, string> _appSettings = new Dictionary<string, string>();
        private readonly Dictionary<string, string> _connectionStrings = new Dictionary<string, string>();

        private BookstoreConfiguration() { }

        /// <summary>
        /// Populate the static helper from the ASP.NET Core IConfiguration root.
        /// This replaces the old constructor that iterated ConfigurationManager.AppSettings.
        /// </summary>
        public static void Initialize(IConfiguration configuration)
        {
            // Flatten all IConfiguration key/value pairs into the app-settings dictionary.
            foreach (var kvp in configuration.AsEnumerable())
            {
                if (kvp.Value == null) continue;

                // Prefer environment-variable overrides (already baked into IConfiguration
                // when ASPNETCORE_ENVIRONMENT variables are present), so we just take
                // whatever IConfiguration reports.
                Instance._appSettings[kvp.Key] = kvp.Value;
            }

            // Populate the connection-strings dictionary from the
            // ConnectionStrings section (mirrors the old ConfigurationManager behaviour).
            var cs = configuration.GetSection("ConnectionStrings");
            if (cs != null)
            {
                foreach (var child in cs.GetChildren())
                {
                    Instance._connectionStrings[child.Key] = child.Value;
                }
            }
        }

        public static void AddSetting(string key, string value)
        {
            Instance._appSettings[key] = value;
        }

        public static string GetSetting(string key)
        {
            Instance._appSettings.TryGetValue(key, out var value);
            return value;
        }

        public static T GetSetting<T>(string key)
        {
            var value = Instance._appSettings[key];
            return (T)Convert.ChangeType(value, typeof(T));
        }

        public static void AddConnectionString(string key, string value)
        {
            Instance._connectionStrings[key] = value;
        }

        public static string GetConnectionString(string key)
        {
            Instance._connectionStrings.TryGetValue(key, out var value);
            return value;
        }
    }
}
