using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Pilotis
{
    /// <summary>Mise à jour de Pilotis lui-même, depuis les versions publiées sur GitHub.</summary>
    public static class Updater
    {
        public const string Repo = "mathiscavroy-ux/Pilotis";
        const string Agent = "Pilotis-Updater";

        public class Release { public Version Version; public string Tag, ExeUrl, ShaUrl, Notes; }

        public static Version Current
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
        }
        public static string CurrentText { get { return Current.ToString(3); } }

        static string ExePath { get { return Environment.ProcessPath; } }
        static string NewPath { get { return Path.Combine(Path.GetDirectoryName(ExePath), "Pilotis.nouveau.exe"); } }
        static string OldPath { get { return Path.Combine(Path.GetDirectoryName(ExePath), "Pilotis.ancien.exe"); } }

        /// <summary>Dernière version publiée, ou null s'il n'y en a pas encore.</summary>
        public static Release Check()
        {
            var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
            req.UserAgent = Agent; req.Accept = "application/vnd.github+json"; req.Timeout = 15000;
            string json;
            try
            {
                using (var resp = req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream())) json = sr.ReadToEnd();
            }
            catch (WebException e)
            {
                var http = e.Response as HttpWebResponse;
                if (http != null && http.StatusCode == HttpStatusCode.NotFound) return null; // aucune version publiée
                throw;
            }
            using (var doc = JsonDocument.Parse(json))
            {
                var root = doc.RootElement;
                var r = new Release { Tag = root.GetProperty("tag_name").GetString() ?? "" };
                JsonElement body;
                r.Notes = root.TryGetProperty("body", out body) && body.ValueKind == JsonValueKind.String ? body.GetString() : "";
                if (!Version.TryParse(r.Tag.TrimStart('v', 'V'), out r.Version)) return null;
                string prefix = "https://github.com/" + Repo + "/releases/download/";
                foreach (var a in root.GetProperty("assets").EnumerateArray())
                {
                    string name = a.GetProperty("name").GetString() ?? "", url = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Equals("Pilotis.exe", StringComparison.OrdinalIgnoreCase)) r.ExeUrl = url;
                    if (name.Equals("Pilotis.exe.sha256", StringComparison.OrdinalIgnoreCase)) r.ShaUrl = url;
                }
                return r.ExeUrl == null ? null : r;
            }
        }

        static HttpWebRequest Get(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = Agent; req.Timeout = 30000; req.ReadWriteTimeout = 60000;
            return req;
        }

        /// <summary>Télécharge la nouvelle version à côté du programme et contrôle son empreinte.</summary>
        public static void Download(Release r, Action<double> progress)
        {
            string file = NewPath;
            using (var resp = Get(r.ExeUrl).GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                long total = resp.ContentLength, done = 0; int read, last = -1;
                var buf = new byte[1 << 18];
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, read); done += read;
                    if (total > 0) { int pct = (int)(done * 100 / total); if (pct != last) { last = pct; progress(pct); } }
                }
            }
            var info = new FileInfo(file);
            using (var f = File.OpenRead(file))
            {
                if (info.Length < 5 * 1024 * 1024 || f.ReadByte() != 'M' || f.ReadByte() != 'Z') { f.Close(); File.Delete(file); throw new InvalidOperationException("Le fichier reçu n'est pas le programme attendu."); }
            }
            if (r.ShaUrl != null)
            {
                string attendu;
                using (var resp = Get(r.ShaUrl).GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream())) attendu = (sr.ReadToEnd().Trim().Split(' ', '\t', '\n', '\r').FirstOrDefault() ?? "").ToLowerInvariant();
                string obtenu;
                using (var sha = SHA256.Create())
                using (var f = File.OpenRead(file)) obtenu = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
                if (attendu.Length != 64 || attendu != obtenu) { File.Delete(file); throw new InvalidOperationException("L'empreinte du fichier téléchargé ne correspond pas à celle publiée."); }
            }
            Log.Write("Nouvelle version de Pilotis téléchargée : " + r.Tag);
        }

        /// <summary>Remplace le programme par la nouvelle version et la lance. Windows autorise à renommer un programme en cours d'exécution.</summary>
        public static void Apply(string args)
        {
            string exe = ExePath;
            if (File.Exists(OldPath)) File.Delete(OldPath);
            File.Move(exe, OldPath);
            try { File.Move(NewPath, exe); }
            catch { File.Move(OldPath, exe); throw; }
            Process.Start(new ProcessStartInfo(exe, args ?? "") { UseShellExecute = false });
        }

        /// <summary>Au démarrage : efface les restes de la mise à jour précédente.</summary>
        public static void Cleanup()
        {
            foreach (string f in new[] { OldPath, NewPath })
                try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }
}
