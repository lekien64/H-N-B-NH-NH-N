using System;
using System.IO;
using System.Web.Script.Serialization;

namespace PatientAppointmentManager.Cloud
{
    public sealed class SupabaseOptions
    {
        public string ProjectUrl { get; set; }
        public string PublishableKey { get; set; }

        public static string ConfigPath
        {
            get
            {
                string folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PatientAppointmentManager");
                Directory.CreateDirectory(folder);
                return Path.Combine(folder, "cloud.json");
            }
        }

        public bool IsConfigured
        {
            get
            {
                Uri uri;
                return !string.IsNullOrWhiteSpace(ProjectUrl)
                    && Uri.TryCreate(ProjectUrl.TrimEnd('/') + "/", UriKind.Absolute, out uri)
                    && (uri.Scheme == Uri.UriSchemeHttps
                        || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))
                    && !string.IsNullOrWhiteSpace(PublishableKey);
            }
        }

        public static SupabaseOptions Load()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return new SupabaseOptions();
                var serializer = new JavaScriptSerializer();
                return serializer.Deserialize<SupabaseOptions>(
                    File.ReadAllText(ConfigPath)) ?? new SupabaseOptions();
            }
            catch
            {
                return new SupabaseOptions();
            }
        }

        // The publishable key is intended for client applications, but it is
        // never a substitute for Auth, RLS, or server-side role checks.
        public void Save()
        {
            if (!IsConfigured)
                throw new InvalidOperationException("Supabase URL hoặc publishable key chưa hợp lệ.");

            var serializer = new JavaScriptSerializer();
            File.WriteAllText(ConfigPath, serializer.Serialize(this));
        }

        public Uri BuildUri(string relativePath)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("Chưa cấu hình Supabase cho máy này.");

            return new Uri(ProjectUrl.TrimEnd('/') + "/" + relativePath.TrimStart('/'));
        }
    }
}
