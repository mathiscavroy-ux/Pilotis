using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Avalonia;
using Avalonia.Media;

namespace Pilotis
{
    static class Program
    {
        public static bool Demo, Auto;
        public const int AutoEveryDays = 7;
        public static string CaptureDir;
        public static double CaptureW, CaptureH;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int MessageBoxW(IntPtr h, string text, string caption, uint type);

        [STAThread]
        public static int Main(string[] args)
        {
            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            string exe = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").ToLowerInvariant();
            // Une copie du programme dont le nom contient « demo » s'ouvre en démonstration : données fictives, rien n'est installé.
            Demo = !windows || args.Any(a => a.StartsWith("--demo", StringComparison.OrdinalIgnoreCase)) || exe.Contains("demo");
            int ic = Array.IndexOf(args, "--capture");
            if (ic >= 0 && ic + 1 < args.Length) { CaptureDir = args[ic + 1]; Demo = true; }
            int it = Array.IndexOf(args, "--taille");
            if (it >= 0 && it + 1 < args.Length) { var t = args[it + 1].Split('x'); CaptureW = double.Parse(t[0]); CaptureH = double.Parse(t[1]); }

            if (args.Contains("--test-maj"))
            {
                var rel = Updater.Check();
                Console.WriteLine(rel == null ? "aucune version publiée" : rel.Version + " | " + rel.ExeUrl + " | " + rel.Sha256 + " | " + rel.Notes + " | actuelle " + Updater.CurrentText + " | plus récente : " + (rel.Version.CompareTo(Updater.Current) > 0));
                return 0;
            }
            int ia = Array.IndexOf(args, "--test-amd");
            if (ia >= 0)
            {
                var pc = new PcInfo { Cpu = "AMD Ryzen 5 5600X", Board = args[ia + 1], Gpu = args[ia + 2] };
                foreach (var r in Engine.CheckAmd(pc)) Console.WriteLine(r.Kind + " | " + r.Label + " | installé " + (r.Installed ?? "-") + " | dernier " + r.Latest + " | " + r.Url + " | " + r.Size + " | maj " + r.HasUpdate);
                return 0;
            }

            // « --auto » : lancé par la tâche planifiée. Rien à faire si l'option est coupée ou si le dernier passage date de moins d'une semaine.
            Auto = windows && !Demo && args.Contains("--auto");
            if (Auto)
            {
                var r = Store.LoadSettings();
                if (!r.AutoDrivers || (r.LastAuto.HasValue && (DateTime.Now - r.LastAuto.Value).TotalDays < AutoEveryDays)) return 0;
            }

            // Installer un pilote demande les droits administrateur : on relance avec l'invite Windows habituelle.
            if (windows && !Demo && !IsAdmin())
            {
                try { Process.Start(new ProcessStartInfo(Environment.ProcessPath, Auto ? "--auto" : "") { UseShellExecute = true, Verb = "runas" }); }
                catch { MessageBoxW(IntPtr.Zero, "Pilotis a besoin des droits administrateur pour installer des pilotes.\nRelance-le et accepte l'invite de Windows.", "Pilotis", 0x40); }
                return 0;
            }

            try
            {
                return AppBuilder.Configure<App>()
                    .UsePlatformDetect()
                    .With(new FontManagerOptions { DefaultFamilyName = "avares://Pilotis/Assets/Fonts#Barlow" })
                    .StartWithClassicDesktopLifetime(args);
            }
            catch (Exception e)
            {
                Log.Write("Arrêt inattendu : " + e);
                if (windows) MessageBoxW(IntPtr.Zero, "Pilotis s'est arrêté sur une erreur :\n" + e.Message + "\n\nLe détail est dans " + Path.Combine(Log.Dir, "pilotis.log"), "Pilotis", 0x30);
                else Console.Error.WriteLine(e);
                return 1;
            }
        }

        static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }
}
