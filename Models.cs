using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Pilotis
{
    public enum DriverState { Ok, Update, Problem, Working, Done, Failed }

    public class Notifier : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise(params string[] names) { var h = PropertyChanged; if (h != null) foreach (var n in names) h(this, new PropertyChangedEventArgs(n)); }
    }

    public static class Palette
    {
        public static readonly IBrush Menthe = new SolidColorBrush(Color.Parse("#3EE0A1"));
        public static readonly IBrush Corail = new SolidColorBrush(Color.Parse("#FF5D6C"));
        public static readonly IBrush Faible = new SolidColorBrush(Color.Parse("#66719A"));
        public static readonly IBrush MentheFond = new SolidColorBrush(Color.Parse("#1F3EE0A1"));
        public static readonly IBrush CorailFond = new SolidColorBrush(Color.Parse("#24FF5D6C"));
        public static readonly IBrush FaibleFond = new SolidColorBrush(Color.Parse("#1F66719A"));
        public static Color AccentA = Color.Parse("#FFB02E"), AccentB = Color.Parse("#FF6A3D");
        public static IBrush Accent = new SolidColorBrush(AccentA);
        public static IBrush AccentFond = new SolidColorBrush(Color.FromArgb(0x26, AccentA.R, AccentA.G, AccentA.B));

        public static Geometry Icon(string key)
        {
            object o;
            if (Application.Current != null && Application.Current.TryFindResource(key, out o)) return o as Geometry;
            return null;
        }
        public static string IconKeyFor(string category)
        {
            switch (category)
            {
                case "Carte graphique": return "IcoGpu";
                case "Écran": return "IcoEcran";
                case "Réseau": return "IcoReseau";
                case "Bluetooth": return "IcoBluetooth";
                case "Audio": return "IcoAudio";
                case "USB": return "IcoUsb";
                case "Clavier et souris": return "IcoSouris";
                case "Chipset et système": return "IcoCarte";
                case "Processeur": return "IcoCpu";
                case "Stockage": return "IcoDisque";
                case "Firmware": return "IcoMemoire";
                case "Imprimante": return "IcoImprimante";
                case "Caméra, scanner": return "IcoCamera";
                case "Sécurité": case "Biométrie": return "IcoEmpreinte";
                case "Batterie": return "IcoBatterie";
                case "Composant logiciel": case "Extension de pilote": return "IcoPuzzle";
                default: return "IcoPuce";
            }
        }
    }

    /// <summary>Une ligne de la liste : un composant et son pilote.</summary>
    public class DriverItem : Notifier
    {
        public string Name { get; set; }
        public string Provider { get; set; }
        public string Category { get; set; }
        public string DeviceClass { get; set; }
        public string InfName { get; set; }
        public string CurrentVersion { get; set; }
        public string CurrentDate { get; set; }
        public DateTime? CurrentDateValue;
        public bool IsGeneric { get; set; }
        public int ProblemCode;
        public string ShortState;   // libellé court de la pastille pour un composant en erreur
        public string Advice;       // conseil affiché dans les détails
        public HashSet<string> HardwareIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> DeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public string Key { get { return (Name + "|" + Provider).ToLowerInvariant(); } }
        public string SubLine { get { return string.IsNullOrEmpty(Provider) ? Category : Category + ", " + Provider; } }
        public Geometry Icon { get { return Palette.Icon(Palette.IconKeyFor(Category)); } }

        // Mise à jour proposée
        public object WuUpdate;        // IUpdate (catalogue Microsoft)
        public string DownloadUrl;     // installeur officiel du fabricant (NVIDIA)
        public string InstallerVersion;
        public string Vendor;          // "nvidia", "amd-chipset" ou "amd-radeon"

        string newVersion = "", newDate = "", source = "", sizeText = "", stateText = "À jour";
        DriverState state = DriverState.Ok;
        bool isSelected, isBusy, isIgnored;
        double progress = -1;

        public string NewVersion { get { return newVersion; } set { newVersion = value; Raise("NewVersion", "HasNew"); } }
        public string NewDate { get { return newDate; } set { newDate = value; Raise("NewDate"); } }
        public string Source { get { return source; } set { source = value; Raise("Source", "SourceLine"); } }
        public string SizeText { get { return sizeText; } set { sizeText = value; Raise("SizeText", "SourceLine"); } }
        public string StateText { get { return stateText; } set { stateText = value; Raise("StateText", "Badge"); } }
        public DriverState State { get { return state; } set { state = value; Raise("State", "CanSelect", "StateBrush", "StateFond", "Badge", "IconBrush", "IsProblem"); } }
        public bool IsProblem { get { return state == DriverState.Problem && DeviceIds.Count > 0; } }
        public bool IsSelected { get { return isSelected; } set { if (isSelected == value) return; isSelected = value; Raise("IsSelected"); var h = SelectionChanged; if (h != null) h(this, EventArgs.Empty); } }
        public bool IsBusy { get { return isBusy; } set { isBusy = value; Raise("IsBusy"); } }
        public bool IsIgnored { get { return isIgnored; } set { isIgnored = value; Raise("IsIgnored", "CanSelect", "StateBrush", "StateFond", "Badge", "IgnoreLabel", "IconBrush"); } }
        /// <summary>0 à 100, ou -1 quand l'avancement n'est pas mesurable.</summary>
        public double Progress { get { return progress; } set { progress = value; Raise("Progress", "IsIndeterminate"); } }
        public bool IsIndeterminate { get { return progress < 0; } }
        public bool CanSelect { get { return state == DriverState.Update && !isIgnored; } }
        public bool HasNew { get { return !string.IsNullOrEmpty(newVersion); } }
        public string SourceLine { get { return string.IsNullOrEmpty(source) ? "" : string.IsNullOrEmpty(sizeText) ? source : source + ", " + sizeText; } }
        public string IgnoreLabel { get { return isIgnored ? "Ne plus ignorer" : "Ignorer ce pilote"; } }

        /// <summary>Texte court de la pastille d'état.</summary>
        public string Badge
        {
            get
            {
                if (isIgnored && state == DriverState.Update) return "Ignoré";
                switch (state)
                {
                    case DriverState.Update: return "Mise à jour";
                    case DriverState.Ok: return "À jour";
                    case DriverState.Failed: return "Échec";
                    case DriverState.Problem: return string.IsNullOrEmpty(ShortState) ? "Erreur" : ShortState;
                    default: return stateText;
                }
            }
        }
        public IBrush StateBrush
        {
            get
            {
                if (isIgnored && state == DriverState.Update) return Palette.Faible;
                switch (state)
                {
                    case DriverState.Update: case DriverState.Working: return Palette.Accent;
                    case DriverState.Problem: case DriverState.Failed: return Palette.Corail;
                    default: return Palette.Menthe;
                }
            }
        }
        public IBrush StateFond
        {
            get
            {
                if (isIgnored && state == DriverState.Update) return Palette.FaibleFond;
                switch (state)
                {
                    case DriverState.Update: case DriverState.Working: return Palette.AccentFond;
                    case DriverState.Problem: case DriverState.Failed: return Palette.CorailFond;
                    default: return Palette.MentheFond;
                }
            }
        }
        public IBrush IconBrush { get { return state == DriverState.Ok || state == DriverState.Done ? Palette.Faible : StateBrush; } }
        public void RefreshColors() { Raise("StateBrush", "StateFond", "IconBrush"); }

        public event EventHandler SelectionChanged;

        public int SortRank
        {
            get
            {
                if (isIgnored && state == DriverState.Update) return 6;
                switch (state)
                {
                    case DriverState.Problem: return 0;
                    case DriverState.Failed: return 1;
                    case DriverState.Working: return 2;
                    case DriverState.Update: return 3;
                    case DriverState.Done: return 4;
                    default: return 5;
                }
            }
        }
    }

    public class GroupHeader { public string Title { get; set; } public string Count { get; set; } }

    public class CategoryTile
    {
        public string Name { get; set; }
        public Geometry Icon { get; set; }
        public string Summary { get; set; }
        public IBrush Brush { get; set; }
        public IBrush Fond { get; set; }
    }

    public class BackupEntry { public string Path { get; set; } public string Title { get; set; } public string Detail { get; set; } }

    public class OldPackage { public string Oem, Inf, FullPath, Provider, Class, Version; public long Size; }

    public class HistoryEntry
    {
        public DateTime When { get; set; }
        public string Name { get; set; }
        public string From { get; set; }
        public string To { get; set; }
        public bool Ok { get; set; }
        public string Note { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public string WhenText { get { return When.ToString("dd/MM/yyyy HH:mm"); } }
        [System.Text.Json.Serialization.JsonIgnore] public string Versions { get { return string.IsNullOrEmpty(From) ? To : From + "  →  " + To; } }
        [System.Text.Json.Serialization.JsonIgnore] public IBrush Brush { get { return Ok ? Palette.Menthe : Palette.Corail; } }
        [System.Text.Json.Serialization.JsonIgnore] public string Result { get { return Ok ? "Installé" : "Échec"; } }
    }

    public class WuDriver
    {
        public object Update;
        public string UpdateId, Title, Model, Provider, DriverClass, HardwareId, Version;
        public DateTime? Date;
        public long Size;
        public bool Optional;
    }

    public class NvidiaResult
    {
        public string GpuName, InstalledVersion, LatestVersion, ReleaseDate, DownloadUrl, SizeText, Kind;
        public bool HasUpdate;
    }

    public class AmdResult
    {
        public string Kind, Label, Installed, Latest, Url;
        public long Size;
        public bool HasUpdate;
    }

    public class PcInfo
    {
        public string Model = "", Windows = "", Cpu = "", Gpu = "", Board = "";
        public int Build;
        public bool HasBattery;
    }
}
