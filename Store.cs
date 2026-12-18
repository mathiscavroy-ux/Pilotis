using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Pilotis
{
    public class Settings
    {
        public bool RestorePoint { get; set; } = true;
        public bool IncludeOptional { get; set; } = true;
        public bool ShowGeneric { get; set; } = false;
        public bool ScanAtStart { get; set; } = true;
        public bool NvidiaStudio { get; set; } = false;
        public bool NvidiaClean { get; set; } = false;
        public string Accent { get; set; } = "braise";
        public List<string> Ignored { get; set; } = new List<string>();
        public DateTime? LastScan { get; set; }
        public bool AutoDrivers { get; set; } = false;
        public bool AutoIncludeGpu { get; set; } = false;
        public bool AutoUpdateApp { get; set; } = true;
        public DateTime? LastAuto { get; set; }
    }

    /// <summary>Réglages et historique, enregistrés dans le dossier de l'utilisateur.</summary>
    public static class Store
    {
        public static bool ReadOnly; // mode démonstration : rien n'est écrit
        static string Dir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pilotis");
                Directory.CreateDirectory(d);
                return d;
            }
        }
        static readonly JsonSerializerOptions Opt = new JsonSerializerOptions { WriteIndented = true };

        public static Settings LoadSettings()
        {
            if (ReadOnly) return new Settings();
            try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(Path.Combine(Dir, "reglages.json"))) ?? new Settings(); }
            catch { return new Settings(); }
        }
        public static void Save(Settings s)
        {
            if (ReadOnly) return;
            try { File.WriteAllText(Path.Combine(Dir, "reglages.json"), JsonSerializer.Serialize(s, Opt)); } catch (Exception e) { Log.Write("Réglages : " + e.Message); }
        }
        public static List<HistoryEntry> LoadHistory()
        {
            if (ReadOnly) return new List<HistoryEntry>();
            try { return JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(Path.Combine(Dir, "historique.json"))) ?? new List<HistoryEntry>(); }
            catch { return new List<HistoryEntry>(); }
        }
        public static void Save(List<HistoryEntry> h)
        {
            if (ReadOnly) return;
            try { File.WriteAllText(Path.Combine(Dir, "historique.json"), JsonSerializer.Serialize(h, Opt)); } catch (Exception e) { Log.Write("Historique : " + e.Message); }
        }
    }
}
