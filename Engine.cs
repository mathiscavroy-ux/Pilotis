using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Pilotis
{
    /// <summary>Un seul fil d'exécution pour tout ce qui touche à Windows Update (objets COM).</summary>
    public class Worker
    {
        readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        public Worker()
        {
            var t = new Thread(() => { foreach (var a in queue.GetConsumingEnumerable()) a(); });
            t.IsBackground = true;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) t.SetApartmentState(ApartmentState.MTA);
            t.Name = "Pilotis";
            t.Start();
        }
        public Task<T> Run<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>();
            queue.Add(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
            return tcs.Task;
        }
        public Task Run(Action a) { return Run<bool>(() => { a(); return true; }); }
    }

    public static class Log
    {
        static readonly object gate = new object();
        public static string Dir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Pilotis");
                try { Directory.CreateDirectory(d); }
                catch { d = Path.Combine(Path.GetTempPath(), "Pilotis"); try { Directory.CreateDirectory(d); } catch { } }
                return d;
            }
        }
        public static void Write(string s)
        {
            try { lock (gate) File.AppendAllText(Path.Combine(Dir, "pilotis.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + Environment.NewLine); }
            catch { }
        }
    }

    public static class Engine
    {
        static readonly CultureInfo Fr = new CultureInfo("fr-FR");

        // ───────────────────────── Machine ─────────────────────────

        public static PcInfo ReadPc()
        {
            var pc = new PcInfo();
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    int.TryParse(Convert.ToString(k.GetValue("CurrentBuildNumber")), out pc.Build);
                    string disp = Convert.ToString(k.GetValue("DisplayVersion"));
                    pc.Windows = (pc.Build >= 22000 ? "Windows 11" : "Windows 10") + (string.IsNullOrEmpty(disp) ? "" : " " + disp);
                }
            }
            catch { pc.Windows = "Windows"; }
            pc.Model = First("SELECT Manufacturer, Model FROM Win32_ComputerSystem", o => Clean(S(o, "Manufacturer")) + " " + Clean(S(o, "Model"))).Trim();
            pc.Board = First("SELECT Manufacturer, Product FROM Win32_BaseBoard", o => Clean(S(o, "Manufacturer")) + " " + Clean(S(o, "Product"))).Trim();
            pc.Cpu = Regex.Replace(First("SELECT Name FROM Win32_Processor", o => S(o, "Name")), @"\s+", " ").Trim();
            var gpus = new List<string>();
            Each("SELECT Name FROM Win32_VideoController", o => { var n = S(o, "Name"); if (n != "" && !gpus.Contains(n)) gpus.Add(n); });
            pc.Gpu = string.Join(", ", gpus);
            int bat = 0; Each("SELECT DeviceID FROM Win32_Battery", o => bat++);
            pc.HasBattery = bat > 0;
            if (pc.Model == "" || pc.Model.IndexOf("System Product Name", StringComparison.OrdinalIgnoreCase) >= 0 || pc.Model.IndexOf("To Be Filled", StringComparison.OrdinalIgnoreCase) >= 0)
                pc.Model = pc.Board;
            // « Gigabyte Technology Co., Ltd. B550 GAMING X V2 » → « Gigabyte B550 GAMING X V2 »
            pc.Model = Regex.Replace(pc.Model, @"Micro-Star International", "MSI", RegexOptions.IgnoreCase);
            pc.Model = Regex.Replace(pc.Model, @"\s*,?\s*\b(Technology|Technologies|Co\.|Ltd\.?|Inc\.?|Corporation|Corp\.?|COMPUTER)(?![\w-])\.?,?", " ", RegexOptions.IgnoreCase);
            pc.Model = Regex.Replace(pc.Model, @"\s+", " ").Trim(' ', ',', '.');
            return pc;
        }

        static string Clean(string s)
        {
            if (s == null) return "";
            s = s.Trim();
            if (s.Equals("System manufacturer", StringComparison.OrdinalIgnoreCase) || s.Equals("Default string", StringComparison.OrdinalIgnoreCase)) return "";
            return s;
        }

        static string S(ManagementBaseObject o, string p)
        {
            try { var v = o[p]; return v == null ? "" : Convert.ToString(v).Trim(); } catch { return ""; }
        }
        static void Each(string wql, Action<ManagementBaseObject> a)
        {
            try
            {
                using (var s = new ManagementObjectSearcher(wql))
                using (var r = s.Get())
                    foreach (ManagementBaseObject o in r) { try { a(o); } finally { o.Dispose(); } }
            }
            catch (Exception e) { Log.Write("WMI " + wql + " : " + e.Message); }
        }
        static string First(string wql, Func<ManagementBaseObject, string> f)
        {
            string res = ""; Each(wql, o => { if (res == "") res = f(o) ?? ""; }); return res;
        }

        // ───────────────────────── Inventaire ─────────────────────────

        static readonly Dictionary<string, string> Categories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            {"DISPLAY","Carte graphique"},{"MONITOR","Écran"},{"NET","Réseau"},{"BLUETOOTH","Bluetooth"},
            {"MEDIA","Audio"},{"AUDIOENDPOINT","Audio"},{"AUDIOPROCESSINGOBJECT","Audio"},{"USB","USB"},{"USBDEVICE","USB"},
            {"HIDCLASS","Clavier et souris"},{"KEYBOARD","Clavier et souris"},{"MOUSE","Clavier et souris"},
            {"SYSTEM","Chipset et système"},{"PROCESSOR","Processeur"},{"HDC","Stockage"},{"SCSIADAPTER","Stockage"},{"DISKDRIVE","Stockage"},
            {"CDROM","Stockage"},{"VOLUME","Stockage"},{"FIRMWARE","Firmware"},{"SOFTWARECOMPONENT","Composant logiciel"},{"SOFTWAREDEVICE","Composant logiciel"},
            {"EXTENSION","Extension de pilote"},{"PRINTER","Imprimante"},{"PRINTQUEUE","Imprimante"},{"IMAGE","Caméra, scanner"},{"CAMERA","Caméra, scanner"},
            {"BIOMETRIC","Biométrie"},{"SECURITYDEVICES","Sécurité"},{"BATTERY","Batterie"},{"PORTS","Ports"},{"WPD","Appareil mobile"},
            {"XNACOMPOSITE","Clavier et souris"},{"XBOXCOMPOSITE","Clavier et souris"},{"SMARTCARDREADER","Lecteur de cartes"},
            {"MTD","Stockage"},{"SENSOR","Capteur"},{"COMPUTER","Chipset et système"},{"NETSERVICE","Réseau"},{"NETTRANS","Réseau"},{"NETCLIENT","Réseau"}
        };
        public static string Category(string cls)
        {
            string c;
            if (!string.IsNullOrEmpty(cls) && Categories.TryGetValue(cls.Replace(" ", ""), out c)) return c;
            return "Autre";
        }

        static readonly HashSet<string> NoiseClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "VOLUME", "VOLUMESNAPSHOT", "LEGACYDRIVER", "PRINTQUEUE", "AUDIOENDPOINT", "SOFTWAREDEVICE", "COMPUTER", "NETSERVICE", "NETTRANS", "NETCLIENT", "WSDPRINTDEVICE" };

        public static List<DriverItem> ReadDevices()
        {
            var map = new Dictionary<string, DriverItem>(StringComparer.OrdinalIgnoreCase);
            Each("SELECT DeviceName, Manufacturer, DriverProviderName, DriverVersion, DriverDate, DeviceClass, HardWareID, DeviceID, InfName FROM Win32_PnPSignedDriver", o =>
            {
                string name = S(o, "DeviceName");
                string ver = S(o, "DriverVersion");
                if (name == "" || ver == "") return;
                string cls = S(o, "DeviceClass");
                string prov = S(o, "DriverProviderName");
                if (prov == "") prov = S(o, "Manufacturer");
                string key = name + "|" + ver + "|" + prov;
                DriverItem it;
                if (!map.TryGetValue(key, out it))
                {
                    DateTime? dt = ParseCimDate(S(o, "DriverDate"));
                    it = new DriverItem
                    {
                        Name = name, Provider = prov, DeviceClass = cls, Category = Category(cls),
                        CurrentVersion = ver, CurrentDateValue = dt, CurrentDate = dt.HasValue ? dt.Value.ToString("d MMM yyyy", Fr) : "",
                        IsGeneric = prov.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) || prov.StartsWith("(", StringComparison.Ordinal) || NoiseClasses.Contains(cls)
                    };
                    map[key] = it;
                }
                string hw = S(o, "HardWareID"); if (hw != "") it.HardwareIds.Add(hw);
                string id = S(o, "DeviceID"); if (id != "") it.DeviceIds.Add(id);
                if (string.IsNullOrEmpty(it.InfName)) it.InfName = S(o, "InfName");
            });
            var list = map.Values.ToList();

            // Composants signalés en erreur par Windows (pilote manquant, démarrage impossible…)
            Each("SELECT Name, Description, PNPDeviceID, ConfigManagerErrorCode, PNPClass, HardwareID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0", o =>
            {
                int code = 0; int.TryParse(S(o, "ConfigManagerErrorCode"), out code);
                if (code == 0 || code == 22 || code == 45) return; // 22 = désactivé volontairement, 45 = débranché
                string id = S(o, "PNPDeviceID");
                var it = list.FirstOrDefault(x => x.DeviceIds.Contains(id));
                if (it == null)
                {
                    string n = S(o, "Name"); if (n == "") n = S(o, "Description"); if (n == "") n = "Périphérique inconnu";
                    string cls = S(o, "PNPClass");
                    it = new DriverItem { Name = n, Provider = "", DeviceClass = cls, Category = Category(cls), CurrentVersion = "Aucun pilote", CurrentDate = "" };
                    it.DeviceIds.Add(id);
                    try { var hw = o["HardwareID"] as string[]; if (hw != null) foreach (var h in hw) it.HardwareIds.Add(h); } catch { }
                    list.Add(it);
                }
                it.IsGeneric = false;
                it.ProblemCode = code;
                DescribeProblem(it);
                it.State = DriverState.Problem;
            });
            return list;
        }

        public static void DescribeProblem(DriverItem it)
        {
            int code = it.ProblemCode;
            bool bluetooth = (it.Name + " " + string.Join(" ", it.DeviceIds)).IndexOf("BTH", StringComparison.OrdinalIgnoreCase) >= 0 || it.Name.IndexOf("Bluetooth", StringComparison.OrdinalIgnoreCase) >= 0;
            switch (code)
            {
                case 28: it.ShortState = "Pilote manquant"; it.StateText = "Aucun pilote n'est installé pour ce composant (code 28)."; break;
                case 10: it.ShortState = "Ne démarre pas"; it.StateText = "Windows n'arrive pas à démarrer ce composant (code 10)."; break;
                case 43: it.ShortState = "Arrêté par Windows"; it.StateText = "Windows a arrêté ce composant parce qu'il a signalé un problème (code 43)."; break;
                case 31: case 39: case 52: it.ShortState = "Pilote refusé"; it.StateText = "Windows n'arrive pas à charger le pilote de ce composant (code " + code + ")."; break;
                default: it.ShortState = "Erreur code " + code; it.StateText = "Windows signale une erreur sur ce composant (code " + code + ")."; break;
            }
            it.Advice = code == 28 ? "Si aucun pilote n'est proposé ici, il faut le prendre sur le site du fabricant du PC ou de la carte mère."
                : bluetooth ? "Pour un appareil Bluetooth (manette, casque, souris), c'est souvent un appareil appairé qui ne répond plus. Ce n'est pas un pilote à mettre à jour : essaie « Redémarrer ce composant », et si ça ne suffit pas, désinstalle-le puis appaire à nouveau l'appareil dans les réglages Bluetooth de Windows."
                : "Ce n'est pas forcément un pilote à mettre à jour : essaie « Redémarrer ce composant » depuis le menu de la ligne, puis la désinstallation pour que Windows le réinstalle.";
        }

        /// <summary>Code d'erreur actuel d'un composant : 0 = il fonctionne, -1 = Windows ne le voit plus.</summary>
        public static int ProblemCodeOf(string deviceId)
        {
            int code = -1;
            string id = deviceId.Replace("\\", "\\\\").Replace("'", "\\'");
            Each("SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID='" + id + "'", o => { int c; if (int.TryParse(S(o, "ConfigManagerErrorCode"), out c)) code = c; });
            return code;
        }

        public static int RestartDevice(string deviceId)
        {
            string o;
            int code = Run(Sys("pnputil.exe"), "/restart-device \"" + deviceId + "\"", out o);
            Log.Write("Redémarrage de " + deviceId + " : code " + code);
            Thread.Sleep(2500);
            return ProblemCodeOf(deviceId);
        }

        public static int ReinstallDevice(string deviceId)
        {
            string o;
            int code = Run(Sys("pnputil.exe"), "/remove-device \"" + deviceId + "\"", out o);
            Log.Write("Désinstallation de " + deviceId + " : code " + code);
            if (code != 0 && code != 3010) throw new InvalidOperationException("Windows a refusé de désinstaller ce composant (code " + code + ").");
            Run(Sys("pnputil.exe"), "/scan-devices", out o);
            Thread.Sleep(5000);
            return ProblemCodeOf(deviceId);
        }

        static DateTime? ParseCimDate(string s)
        {
            if (s == null || s.Length < 8) return null;
            DateTime d;
            if (DateTime.TryParseExact(s.Substring(0, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
            return null;
        }

        // ───────────────────────── Catalogue Microsoft (Windows Update) ─────────────────────────

        static dynamic session;
        static dynamic Session
        {
            get
            {
                if (session == null)
                {
                    session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session", true));
                    session.ClientApplicationID = "Pilotis";
                }
                return session;
            }
        }

        public static List<WuDriver> SearchCatalog(bool includeOptional)
        {
            var found = new Dictionary<string, WuDriver>();
            dynamic searcher = Session.CreateUpdateSearcher();
            searcher.ServerSelection = 2; // serveurs Windows Update de Microsoft
            searcher.Online = true;
            Collect(searcher, "IsInstalled=0 and IsHidden=0 and Type='Driver'", false, found, true);
            if (includeOptional) Collect(searcher, "IsInstalled=0 and IsHidden=0 and Type='Driver' and DeploymentAction='OptionalInstallation'", true, found, false);
            Log.Write("Catalogue Microsoft : " + found.Count + " pilote(s) proposé(s)");
            return found.Values.ToList();
        }

        static void Collect(dynamic searcher, string criteria, bool optional, Dictionary<string, WuDriver> found, bool mustSucceed)
        {
            dynamic result;
            try { result = searcher.Search(criteria); }
            catch (Exception e)
            {
                Log.Write("Recherche '" + criteria + "' : " + e.Message);
                if (mustSucceed) throw;
                return;
            }
            int n = result.Updates.Count;
            for (int i = 0; i < n; i++)
            {
                dynamic u = result.Updates.Item(i);
                var d = new WuDriver { Update = u, Optional = optional };
                try { d.UpdateId = (string)u.Identity.UpdateID; } catch { d.UpdateId = Guid.NewGuid().ToString(); }
                if (found.ContainsKey(d.UpdateId)) continue;
                try { d.Title = (string)u.Title; } catch { d.Title = "Pilote"; }
                try { d.Model = (string)u.DriverModel; } catch { }
                try { d.Provider = (string)u.DriverProvider; } catch { }
                try { d.DriverClass = (string)u.DriverClass; } catch { }
                try { d.HardwareId = (string)u.DriverHardwareID; } catch { }
                try { d.Date = (DateTime)u.DriverVerDate; } catch { }
                try { d.Size = (long)Convert.ToDecimal(u.MaxDownloadSize); } catch { }
                var m = Regex.Matches(d.Title ?? "", @"\d+\.\d+\.\d+(?:\.\d+)?");
                if (m.Count > 0) d.Version = m[m.Count - 1].Value;
                found[d.UpdateId] = d;
                Log.Write("  " + (optional ? "[facultatif] " : "") + d.Title + " | " + d.HardwareId);
            }
        }

        /// <summary>Rattache les pilotes du catalogue aux composants détectés.</summary>
        public static void ApplyCatalog(List<DriverItem> items, List<WuDriver> drivers)
        {
            foreach (var d in drivers.OrderBy(x => x.Optional))
            {
                DriverItem it = null;
                if (!string.IsNullOrEmpty(d.HardwareId)) it = items.FirstOrDefault(x => x.HardwareIds.Contains(d.HardwareId));
                if (it == null && !string.IsNullOrEmpty(d.Model)) it = items.FirstOrDefault(x => string.Equals(x.Name, d.Model, StringComparison.OrdinalIgnoreCase));

                if (it != null && it.State != DriverState.Problem)
                {
                    int cmp = CompareVersions(d.Version, it.CurrentVersion);
                    bool newer = cmp > 0 || (cmp == int.MinValue && d.Date.HasValue && it.CurrentDateValue.HasValue && d.Date.Value.Date > it.CurrentDateValue.Value.Date);
                    // Les pilotes « facultatifs » de Windows Update sont parfois plus anciens que celui installé : on ne garde que ceux qui sont vraiment plus récents.
                    if (!newer && (d.Optional || cmp <= 0 && cmp != int.MinValue)) { Log.Write("  ignoré (pas plus récent) : " + d.Title); continue; }
                }
                if (it == null)
                {
                    if (d.Optional) { Log.Write("  ignoré (facultatif, composant non identifié) : " + d.Title); continue; }
                    it = new DriverItem
                    {
                        Name = string.IsNullOrEmpty(d.Model) ? d.Title : d.Model, Provider = d.Provider ?? "", DeviceClass = d.DriverClass ?? "",
                        Category = Category(d.DriverClass), CurrentVersion = "", CurrentDate = ""
                    };
                    items.Add(it);
                }
                if (it.WuUpdate != null) continue; // déjà une proposition pour ce composant
                it.WuUpdate = d.Update;
                it.NewVersion = d.Version ?? "";
                it.NewDate = d.Date.HasValue ? d.Date.Value.ToString("d MMM yyyy", Fr) : "";
                it.Source = "Microsoft";
                it.SizeText = FormatSize(d.Size);
                it.IsGeneric = false;
                if (it.State == DriverState.Problem) it.StateText = it.StateText + " Un pilote officiel a été trouvé.";
                else it.StateText = "Mise à jour disponible";
                it.State = DriverState.Update;
                it.IsSelected = true;
            }
        }

        /// <summary>Compare deux versions. int.MinValue si la comparaison est impossible.</summary>
        public static int CompareVersions(string a, string b)
        {
            Version va, vb;
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || !Version.TryParse(a, out va) || !Version.TryParse(b, out vb)) return int.MinValue;
            return va.CompareTo(vb);
        }

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "";
            double mo = bytes / 1048576.0;
            if (mo >= 1024) return (mo / 1024).ToString("0.0", Fr) + " Go";
            if (mo >= 1) return mo.ToString("0", Fr) + " Mo";
            return Math.Max(1, bytes / 1024).ToString(Fr) + " Ko";
        }

        public class InstallOutcome { public bool Ok, Reboot; public string Message = ""; }

        public static InstallOutcome InstallFromCatalog(DriverItem it, Action<string> step)
        {
            var res = new InstallOutcome();
            dynamic u = it.WuUpdate;
            try { if (!(bool)u.EulaAccepted) u.AcceptEula(); } catch { }
            dynamic coll = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl", true));
            coll.Add(u);

            bool downloaded = false;
            try { downloaded = (bool)u.IsDownloaded; } catch { }
            if (!downloaded)
            {
                step("Téléchargement");
                dynamic dl = Session.CreateUpdateDownloader();
                dl.Updates = coll;
                dynamic dr = dl.Download();
                int rc = (int)dr.ResultCode;
                if (rc != 2 && rc != 3) { res.Message = "Téléchargement refusé par Windows Update (" + Hex(dr.HResult) + ")"; return res; }
            }
            step("Installation");
            dynamic inst = Session.CreateUpdateInstaller();
            inst.Updates = coll;
            dynamic ir = inst.Install();
            int code = (int)ir.ResultCode;
            res.Ok = code == 2 || code == 3;
            try { res.Reboot = (bool)ir.RebootRequired; } catch { }
            if (!res.Ok) res.Message = "Installation refusée par Windows (" + Hex(ir.HResult) + ")";
            return res;
        }

        static string Hex(object hr) { try { return "0x" + Convert.ToInt32(hr).ToString("X8"); } catch { return "erreur inconnue"; } }

        public static string Explain(Exception e)
        {
            var c = e as COMException;
            uint hr = c != null ? (uint)c.ErrorCode : (uint)e.HResult;
            switch (hr)
            {
                case 0x80072EE2: case 0x80072EE7: case 0x80072EFD: case 0x80072EFE: case 0x8024402C: case 0x80240438: case 0x8024401C:
                    return "Pas de connexion aux serveurs de Microsoft. Vérifie ta connexion internet puis relance l'analyse.";
                case 0x80070422:
                    return "Le service Windows Update est désactivé sur ce PC. Réactive-le dans les services Windows puis relance l'analyse.";
                case 0x8024002E: case 0x8024500C:
                    return "Windows Update est bloqué par une stratégie sur ce PC.";
                case 0x80240016: case 0x8024001E:
                    return "Windows Update est déjà occupé par une autre installation. Réessaie dans quelques minutes.";
            }
            return "Windows Update a répondu par une erreur (0x" + hr.ToString("X8") + "). " + e.Message;
        }

        // ───────────────────────── NVIDIA (nvidia.com) ─────────────────────────

        const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Pilotis/1.0";

        static string HttpGet(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = UserAgent; req.Timeout = 20000; req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), System.Text.Encoding.UTF8))
                return sr.ReadToEnd();
        }

        public static NvidiaResult CheckNvidia(PcInfo pc, bool studio)
        {
            string gpu = "", wmiVer = "";
            Each("SELECT Name, DriverVersion FROM Win32_VideoController", o =>
            {
                string n = S(o, "Name");
                if (gpu == "" && n.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0) { gpu = n; wmiVer = S(o, "DriverVersion"); }
            });
            if (gpu == "") return null;
            var res = new NvidiaResult { GpuName = gpu, InstalledVersion = NvidiaVersion(wmiVer) };

            // Liste officielle des produits : nom de la carte → identifiants de recherche
            var series = new Dictionary<string, string>();
            try
            {
                foreach (var e in XDocument.Parse(HttpGet("https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=2")).Descendants("LookupValue"))
                    series[((string)e.Element("Value") ?? "").Trim()] = ((string)e.Element("Name") ?? "").Trim();
            }
            catch (Exception e) { Log.Write("NVIDIA séries : " + e.Message); }

            var doc = XDocument.Parse(HttpGet("https://www.nvidia.com/Download/API/lookupValueSearch.aspx?TypeID=3"));
            string wanted = Norm(gpu);
            var candidates = new List<Tuple<string, string, bool>>(); // pfid, psid, portable
            foreach (var e in doc.Descendants("LookupValue"))
            {
                string name = ((string)e.Element("Name") ?? "").Trim();
                if (Norm(name) != wanted) continue;
                string pfid = ((string)e.Element("Value") ?? "").Trim();
                string psid = ((string)e.Attribute("ParentID") ?? "").Trim();
                string sname; series.TryGetValue(psid, out sname);
                bool mobile = (sname ?? "").IndexOf("Notebook", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Laptop", StringComparison.OrdinalIgnoreCase) >= 0;
                candidates.Add(Tuple.Create(pfid, psid, mobile));
            }
            if (candidates.Count == 0) { Log.Write("NVIDIA : carte non trouvée dans la liste officielle : " + gpu); return res; }
            var pick = candidates.FirstOrDefault(c => c.Item3 == pc.HasBattery) ?? candidates[0];

            int osId = pc.Build >= 22000 ? 135 : 57;
            string json = HttpGet("https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php?func=DriverManualLookup"
                + "&psid=" + pick.Item2 + "&pfid=" + pick.Item1 + "&osID=" + osId
                + "&languageCode=1036&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=" + (studio ? "1" : "0") + "&qnf=0&sort1=0&numberOfResults=1");
            res.LatestVersion = Field(json, "Version");
            res.DownloadUrl = Field(json, "DownloadURL");
            res.ReleaseDate = Field(json, "ReleaseDateTime");
            DateTime sortie;
            if (DateTime.TryParseExact(res.ReleaseDate, new[] { "yyyy MMMM d", "yyyy MMM d" }, Fr, DateTimeStyles.None, out sortie)
                || DateTime.TryParse(res.ReleaseDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out sortie))
                res.ReleaseDate = sortie.ToString("d MMM yyyy", Fr);
            res.SizeText = Field(json, "DownloadURLFileSize").Replace("GB", "Go").Replace("MB", "Mo").Replace(".", ",");
            res.Kind = Field(json, "Name");
            Uri uri;
            bool urlOk = Uri.TryCreate(res.DownloadUrl, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.EndsWith(".nvidia.com", StringComparison.OrdinalIgnoreCase);
            if (!urlOk) { res.DownloadUrl = null; return res; }
            res.HasUpdate = CompareVersions(res.LatestVersion, res.InstalledVersion) > 0;
            Log.Write("NVIDIA : " + gpu + " installé " + res.InstalledVersion + ", dernier " + res.LatestVersion);
            return res;
        }

        static string Norm(string s)
        {
            s = Regex.Replace(s ?? "", @"\(R\)|\(TM\)|®|™", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"^\s*NVIDIA\s+", "", RegexOptions.IgnoreCase);
            return Regex.Replace(s, @"\s+", " ").Trim().ToLowerInvariant();
        }

        static string Field(string json, string name)
        {
            var m = Regex.Match(json ?? "", "\"" + name + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? Uri.UnescapeDataString(m.Groups[1].Value) : "";
        }

        /// <summary>« 32.0.15.6094 » (Windows) → « 560.94 » (numérotation NVIDIA).</summary>
        public static string NvidiaVersion(string wmi)
        {
            string digits = (wmi ?? "").Replace(".", "");
            if (digits.Length < 5) return wmi ?? "";
            string last = digits.Substring(digits.Length - 5);
            return last.Substring(0, 3) + "." + last.Substring(3);
        }

        public static void ApplyNvidia(List<DriverItem> items, NvidiaResult nv)
        {
            if (nv == null) return;
            var it = items.FirstOrDefault(x => string.Equals(x.Name, nv.GpuName, StringComparison.OrdinalIgnoreCase))
                  ?? items.FirstOrDefault(x => string.Equals(x.DeviceClass, "DISPLAY", StringComparison.OrdinalIgnoreCase) && x.Name.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0);
            if (it == null) return;
            it.IsGeneric = false;
            if (!string.IsNullOrEmpty(nv.InstalledVersion)) it.CurrentVersion = nv.InstalledVersion;
            if (string.IsNullOrEmpty(nv.LatestVersion)) return;
            // nvidia.com fait foi pour la carte graphique : on écarte la proposition du catalogue Microsoft, toujours plus ancienne ou identique.
            it.WuUpdate = null;
            if (nv.HasUpdate)
            {
                it.Vendor = "nvidia"; it.DownloadUrl = nv.DownloadUrl; it.InstallerVersion = nv.LatestVersion;
                it.NewVersion = nv.LatestVersion; it.NewDate = nv.ReleaseDate; it.Source = "NVIDIA"; it.SizeText = nv.SizeText;
                it.State = DriverState.Update; it.StateText = "Mise à jour disponible"; it.IsSelected = true;
            }
            else
            {
                it.NewVersion = ""; it.NewDate = ""; it.Source = "NVIDIA"; it.SizeText = "";
                it.IsSelected = false; it.State = DriverState.Ok; it.StateText = "À jour";
            }
        }

        // ───────────────────────── AMD (amd.com) ─────────────────────────

        const string Navigateur = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        const string AmdPages = "https://www.amd.com/en/support/downloads/drivers.html/";

        static string AmdGet(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = Navigateur; req.Accept = "text/html,application/xhtml+xml"; req.Timeout = 25000;
            req.Headers["Accept-Language"] = "en-US,en;q=0.9";
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), System.Text.Encoding.UTF8))
                return sr.ReadToEnd();
        }

        static long AmdSize(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "HEAD"; req.UserAgent = Navigateur; req.Referer = "https://www.amd.com/"; req.Timeout = 15000;
                using (var resp = req.GetResponse()) return resp.ContentLength;
            }
            catch { return 0; }
        }

        static readonly string[] Am4 = { "A320", "B350", "X370", "B450", "X470", "A520", "B550", "X570" };
        static readonly string[] Am5 = { "A620", "B650", "B650E", "X670", "X670E", "B840", "B850", "X870", "X870E" };

        /// <summary>« Gigabyte B550 GAMING X V2 » → page « chipsets/am4/b550 ». Null si la carte mère n'est pas une AMD reconnue.</summary>
        public static string AmdChipsetPage(string board, out string chipset)
        {
            chipset = null;
            foreach (Match m in Regex.Matches(board ?? "", @"(?<![A-Za-z0-9])([ABX]\d{3})(E)?", RegexOptions.IgnoreCase))
            {
                string baseName = m.Groups[1].Value.ToUpperInvariant(), withE = baseName + (m.Groups[2].Success ? "E" : "");
                foreach (string cand in new[] { withE, baseName })
                {
                    if (Am4.Contains(cand)) { chipset = cand; return "chipsets/am4/" + cand.ToLowerInvariant(); }
                    if (Am5.Contains(cand)) { chipset = cand; return "chipsets/am5/" + cand.ToLowerInvariant(); }
                }
            }
            return null;
        }

        /// <summary>« AMD Radeon RX 7800 XT » → page de la carte sur amd.com. Null pour une carte non gérée (portable, ancienne série, puce intégrée).</summary>
        public static string AmdRadeonPage(string gpu)
        {
            var m = Regex.Match(gpu ?? "", @"Radeon\s*(?:\(TM\))?\s*RX\s*([5679])(\d{3})([MS])?\s*(XTX|XT|GRE)?", RegexOptions.IgnoreCase);
            if (!m.Success || m.Groups[3].Success) return null;
            string slug = "amd-radeon-rx-" + m.Groups[1].Value + m.Groups[2].Value + (m.Groups[4].Success ? "-" + m.Groups[4].Value.ToLowerInvariant() : "");
            return "graphics/radeon-rx/radeon-rx-" + m.Groups[1].Value + "000-series/" + slug;
        }

        public static AmdResult ParseAmdChipset(string html)
        {
            var m = Regex.Match(html ?? "", @"https://drivers\.amd\.com/drivers/amd_chipset_software_(\d+(?:\.\d+){2,3})\.exe", RegexOptions.IgnoreCase);
            return m.Success ? new AmdResult { Kind = "amd-chipset", Latest = m.Groups[1].Value, Url = m.Value } : null;
        }

        public static AmdResult ParseAmdRadeon(string html)
        {
            var m = Regex.Match(html ?? "", @"https://drivers\.amd\.com/drivers/whql-amd-software-adrenalin-edition-(\d+\.\d+\.\d+)-[A-Za-z0-9._-]*\.exe", RegexOptions.IgnoreCase);
            return m.Success ? new AmdResult { Kind = "amd-radeon", Latest = m.Groups[1].Value, Url = m.Value } : null;
        }

        /// <summary>Version d'un programme installé, lue dans la liste « Applications installées » de Windows.</summary>
        public static string InstalledProgramVersion(string name, bool exact)
        {
            foreach (string root in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(root))
                    {
                        if (k == null) continue;
                        foreach (string sub in k.GetSubKeyNames())
                            using (var e = k.OpenSubKey(sub))
                            {
                                string dn = e == null ? null : e.GetValue("DisplayName") as string;
                                if (dn == null) continue;
                                bool ok = exact ? dn.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) : dn.StartsWith(name, StringComparison.OrdinalIgnoreCase);
                                string v = ok ? e.GetValue("DisplayVersion") as string : null;
                                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                            }
                    }
                }
                catch { }
            }
            return null;
        }

        static string RadeonSoftwareVersion()
        {
            string v = InstalledProgramVersion("AMD Software", true);
            if (v != null) return v;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                        {
                            try { using (var e = k.OpenSubKey(sub)) { var r = e == null ? null : e.GetValue("RadeonSoftwareVersion") as string; if (!string.IsNullOrWhiteSpace(r)) return r.Trim(); } }
                            catch { }
                        }
            }
            catch { }
            return null;
        }

        public static List<AmdResult> CheckAmd(PcInfo pc)
        {
            var list = new List<AmdResult>();
            if (pc.Cpu.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string chip;
                string page = AmdChipsetPage(pc.Board + " " + pc.Model, out chip);
                if (page != null)
                {
                    var r = ParseAmdChipset(AmdGet(AmdPages + page + ".html"));
                    if (r != null)
                    {
                        r.Label = "AMD Chipset Software (" + chip + ")";
                        r.Installed = InstalledProgramVersion("AMD Chipset Software", false);
                        r.HasUpdate = r.Installed == null || CompareVersions(r.Latest, r.Installed) > 0;
                        if (r.HasUpdate) r.Size = AmdSize(r.Url);
                        list.Add(r);
                        Log.Write("AMD chipset " + chip + " : installé " + (r.Installed ?? "aucun") + ", dernier " + r.Latest);
                    }
                    else Log.Write("AMD chipset " + chip + " : aucun lien trouvé sur la page");
                }
                else Log.Write("AMD : chipset non reconnu dans « " + pc.Board + " »");
            }
            foreach (string gpu in pc.Gpu.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries))
            {
                string page = AmdRadeonPage(gpu);
                if (page == null) continue;
                var r = ParseAmdRadeon(AmdGet(AmdPages + page + ".html"));
                if (r == null) { Log.Write("AMD Radeon : aucun lien trouvé pour " + gpu); break; }
                r.Label = gpu;
                r.Installed = RadeonSoftwareVersion();
                r.HasUpdate = r.Installed != null && CompareVersions(r.Latest, r.Installed) > 0;
                if (r.HasUpdate) r.Size = AmdSize(r.Url);
                list.Add(r);
                Log.Write("AMD Radeon " + gpu + " : installé " + (r.Installed ?? "inconnu") + ", dernier " + r.Latest);
                break;
            }
            return list;
        }

        public static void ApplyAmd(List<DriverItem> items, List<AmdResult> results)
        {
            foreach (var r in results ?? new List<AmdResult>())
            {
                DriverItem it;
                if (r.Kind == "amd-chipset")
                {
                    it = new DriverItem { Name = r.Label, Provider = "AMD", DeviceClass = "SYSTEM", Category = Category("SYSTEM"), CurrentVersion = r.Installed ?? "Non installé", CurrentDate = "" };
                    items.Add(it);
                }
                else
                {
                    it = items.FirstOrDefault(x => string.Equals(x.Name, r.Label, StringComparison.OrdinalIgnoreCase))
                      ?? items.FirstOrDefault(x => string.Equals(x.DeviceClass, "DISPLAY", StringComparison.OrdinalIgnoreCase) && x.Name.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (it == null || r.Installed == null) continue;
                    it.CurrentVersion = r.Installed;
                    it.WuUpdate = null; // amd.com fait foi pour la carte graphique
                    it.NewVersion = ""; it.NewDate = ""; it.SizeText = "";
                    it.IsSelected = false; it.State = DriverState.Ok; it.StateText = "À jour";
                }
                it.IsGeneric = false;
                it.Source = "AMD";
                if (!r.HasUpdate) continue;
                it.Vendor = r.Kind; it.DownloadUrl = r.Url; it.InstallerVersion = r.Latest;
                it.NewVersion = r.Latest; it.SizeText = FormatSize(r.Size);
                it.StateText = "Mise à jour disponible"; it.State = DriverState.Update; it.IsSelected = true;
            }
        }

        // ───────────────────────── Installeur officiel d'un fabricant (NVIDIA, AMD) ─────────────────────────

        static bool SameVersion(string a, string b) { return a != null && b != null && (a == b || CompareVersions(a, b) == 0); }

        public static InstallOutcome InstallFromVendor(DriverItem it, Action<string> step, Action<double> progress, bool nvidiaClean)
        {
            var res = new InstallOutcome();
            bool amd = (it.Vendor ?? "").StartsWith("amd");
            string marque = amd ? "AMD" : "NVIDIA", signataire = amd ? "Advanced Micro Devices" : "NVIDIA Corporation";
            Uri uri;
            if (!Uri.TryCreate(it.DownloadUrl, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.Host.EndsWith(amd ? ".amd.com" : ".nvidia.com", StringComparison.OrdinalIgnoreCase))
            { res.Message = "Adresse de téléchargement inattendue, rien n'a été téléchargé."; return res; }

            string dir = Path.Combine(Log.Dir, "Téléchargements");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, (it.Vendor ?? "nvidia") + "-" + it.InstallerVersion + ".exe");

            step("Téléchargement");
            var req = (HttpWebRequest)WebRequest.Create(it.DownloadUrl);
            req.UserAgent = amd ? Navigateur : UserAgent; req.Timeout = 30000; req.ReadWriteTimeout = 60000;
            if (amd) req.Referer = "https://www.amd.com/"; // amd.com n'envoie le fichier que si la demande vient de son site
            using (var resp = req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                long total = resp.ContentLength, done = 0; int read, lastPct = -1;
                var buf = new byte[1 << 18];
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, read); done += read;
                    if (total > 0) { int pct = (int)(done * 100 / total); if (pct != lastPct) { lastPct = pct; progress(pct); } }
                }
            }

            step("Vérification de la signature");
            progress(-1);
            if (!Native.IsTrustedSignature(file) || Native.SignerOf(file).IndexOf(signataire, StringComparison.OrdinalIgnoreCase) < 0)
            {
                try { File.Delete(file); } catch { }
                res.Message = "Le fichier téléchargé n'est pas signé par " + marque + ", il a été supprimé.";
                return res;
            }

            step("Installation");
            string args = it.Vendor == "amd-chipset" ? "/S" : it.Vendor == "amd-radeon" ? "-install" : nvidiaClean ? "-s -n -clean" : "-s -n";
            int code;
            using (var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false }))
            {
                p.WaitForExit();
                code = p.ExitCode;
            }
            Log.Write("Installeur " + marque + " (" + args + ") : code de sortie " + code);

            // Contrôle direct : la version vue par Windows est-elle bien la nouvelle ?
            string now = "";
            if (it.Vendor == "amd-chipset") now = InstalledProgramVersion("AMD Chipset Software", false) ?? "";
            else if (it.Vendor == "amd-radeon") now = RadeonSoftwareVersion() ?? "";
            else Each("SELECT Name, DriverVersion FROM Win32_VideoController", o => { if (S(o, "Name").IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0) now = NvidiaVersion(S(o, "DriverVersion")); });
            bool match = SameVersion(now, it.InstallerVersion);
            if (amd)
            {
                res.Ok = match || code == 0 || code == 3010;
                res.Reboot = res.Ok && (it.Vendor == "amd-chipset" || code == 3010 || !match);
            }
            else
            {
                // Codes documentés par NVIDIA : 0 = réussi, 1 = réussi mais redémarrage nécessaire.
                res.Ok = match || code == 0 || code == 1;
                res.Reboot = res.Ok && (code == 1 || !match);
            }
            if (res.Ok) { try { File.Delete(file); } catch { } }
            else res.Message = "L'installeur " + marque + " s'est arrêté (code " + code + "). Il reste disponible dans " + dir + " pour une installation manuelle.";
            return res;
        }

        // ───────────────────────── Sécurité : point de restauration, sauvegarde ─────────────────────────

        public static string CreateRestorePoint()
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\default"); scope.Connect();
                using (var cls = new ManagementClass(scope, new ManagementPath("SystemRestore"), null))
                {
                    object r = cls.InvokeMethod("CreateRestorePoint", new object[] { "Pilotis : avant la mise à jour des pilotes", 10, 100 });
                    int code = Convert.ToInt32(r);
                    if (code == 0) return null;
                    return code == 1058 ? "La restauration du système est désactivée sur ce PC : pas de point de restauration créé." : "Point de restauration non créé (code " + code + ").";
                }
            }
            catch (Exception e)
            {
                Log.Write("Point de restauration : " + e.Message);
                return "Point de restauration non créé : la restauration du système est probablement désactivée.";
            }
        }

        public static string BackupRoot
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pilotis", "Sauvegardes"); }
        }

        static int Run(string exe, string args, out string output)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            using (var p = Process.Start(psi))
            {
                p.ErrorDataReceived += (s, e) => { };
                p.BeginErrorReadLine();
                output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }
        static string Sys(string exe) { return Path.Combine(Environment.SystemDirectory, exe); }

        public static string BackupDrivers(out int count)
        {
            string dest = Path.Combine(BackupRoot, DateTime.Now.ToString("yyyy-MM-dd HH'h'mm"));
            Directory.CreateDirectory(dest);
            string o;
            int code = Run(Sys("pnputil.exe"), "/export-driver * \"" + dest + "\"", out o);
            count = Directory.GetDirectories(dest).Length;
            Log.Write("Sauvegarde : " + count + " pilote(s) dans " + dest + " (code " + code + ")");
            if (count == 0) { try { Directory.Delete(dest, true); } catch { } throw new InvalidOperationException("Windows n'a exporté aucun pilote (code " + code + ")."); }
            return dest;
        }

        public static List<BackupEntry> ListBackups()
        {
            var list = new List<BackupEntry>();
            try
            {
                if (!Directory.Exists(BackupRoot)) return list;
                foreach (var d in Directory.GetDirectories(BackupRoot).OrderByDescending(x => Directory.GetCreationTime(x)))
                {
                    long size = 0;
                    try { size = new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
                    int n = 0; try { n = Directory.GetDirectories(d).Length; } catch { }
                    var when = Directory.GetCreationTime(d);
                    list.Add(new BackupEntry { Path = d, Title = "Sauvegarde du " + when.ToString("d MMMM yyyy 'à' HH'h'mm", Fr), Detail = n + (n > 1 ? " pilotes, " : " pilote, ") + FormatSize(size) });
                }
            }
            catch (Exception e) { Log.Write("Liste des sauvegardes : " + e.Message); }
            return list;
        }

        /// <summary>Réinstalle tous les pilotes d'une sauvegarde. Renvoie vrai si un redémarrage est demandé.</summary>
        public static bool RestoreBackup(string dir)
        {
            string o;
            int code = Run(Sys("pnputil.exe"), "/add-driver \"" + Path.Combine(dir, "*.inf") + "\" /subdirs /install", out o);
            Log.Write("Restauration de " + dir + " : code " + code);
            if (code != 0 && code != 3010 && code != 259) throw new InvalidOperationException("Windows a refusé la restauration (code " + code + ").");
            return code == 3010;
        }

        public static void DeleteBackup(string dir)
        {
            // Garde-fou : on ne supprime que dans le dossier des sauvegardes de Pilotis.
            string full = Path.GetFullPath(dir), root = Path.GetFullPath(BackupRoot);
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Dossier hors des sauvegardes de Pilotis.");
            Directory.Delete(full, true);
        }

        // ───────────────────────── Nettoyage des anciens paquets de pilotes ─────────────────────────

        public static List<OldPackage> FindOldPackages()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Each("SELECT InfName FROM Win32_PnPSignedDriver", o => { var n = S(o, "InfName"); if (n != "") used.Add(n); });

            string json;
            int code = Run(Sys(@"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; @(Get-WindowsDriver -Online | Select-Object Driver,OriginalFileName,ProviderName,ClassName,Version) | ConvertTo-Json -Compress\"", out json);
            if (code != 0 || string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("Windows n'a pas renvoyé la liste des paquets de pilotes (code " + code + ").");

            var all = new List<OldPackage>();
            using (var doc = System.Text.Json.JsonDocument.Parse(json.Substring(json.IndexOfAny(new[] { '[', '{' }))))
            {
                var root = doc.RootElement;
                var rows = root.ValueKind == System.Text.Json.JsonValueKind.Array ? root.EnumerateArray().ToList() : new List<System.Text.Json.JsonElement> { root };
                foreach (var r in rows)
                {
                    Func<string, string> g = k => { System.Text.Json.JsonElement v; return r.TryGetProperty(k, out v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : ""; };
                    var p = new OldPackage { Oem = g("Driver"), FullPath = g("OriginalFileName"), Provider = g("ProviderName"), Class = g("ClassName"), Version = g("Version") };
                    if (p.Oem == "" || p.FullPath == "") continue;
                    p.Inf = Path.GetFileName(p.FullPath);
                    all.Add(p);
                }
            }

            var old = new List<OldPackage>();
            foreach (var grp in all.GroupBy(p => (p.Inf + "|" + p.Provider + "|" + p.Class).ToLowerInvariant()))
            {
                if (grp.Count() < 2) continue;
                var parsed = grp.Select(p => { Version v; return new { p, v = Version.TryParse(p.Version, out v) ? v : null }; }).ToList();
                if (parsed.Any(x => x.v == null)) continue; // version illisible : on ne touche à rien
                var newest = parsed.OrderByDescending(x => x.v).First();
                foreach (var x in parsed)
                {
                    if (x == newest || x.v.CompareTo(newest.v) >= 0) continue;
                    if (used.Contains(x.p.Oem)) continue; // encore utilisé par un composant
                    try { x.p.Size = new DirectoryInfo(Path.GetDirectoryName(x.p.FullPath)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
                    old.Add(x.p);
                }
            }
            Log.Write("Nettoyage : " + old.Count + " ancien(s) paquet(s) sur " + all.Count);
            return old;
        }

        /// <summary>Supprime les anciens paquets, sans forcer : Windows refuse de lui-même tout paquet encore utilisé.</summary>
        public static int DeletePackages(List<OldPackage> list, out long freed)
        {
            int done = 0; freed = 0;
            foreach (var p in list)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(p.Oem, @"^oem\d+\.inf$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                string o;
                int code = Run(Sys("pnputil.exe"), "/delete-driver " + p.Oem, out o);
                Log.Write("  suppression " + p.Oem + " (" + p.Inf + " " + p.Version + ") : code " + code);
                if (code == 0) { done++; freed += p.Size; }
            }
            return done;
        }

        // ───────────────────────── Mise à jour automatique des pilotes (tâche planifiée Windows) ─────────────────────────

        const string TaskName = "PilotisAuto";

        /// <summary>Crée ou retire la tâche Windows qui lance « Pilotis --auto » quelques minutes après l'ouverture de session, avec les droits administrateur.</summary>
        public static void SetAutoTask(bool enable)
        {
            string o;
            int code;
            if (enable)
                code = Run(Sys("schtasks.exe"), "/Create /TN " + TaskName + " /TR \"\\\"" + Environment.ProcessPath + "\\\" --auto\" /SC ONLOGON /DELAY 0003:00 /RL HIGHEST /F", out o);
            else
            {
                code = Run(Sys("schtasks.exe"), "/Delete /TN " + TaskName + " /F", out o);
                if (code == 1) code = 0; // la tâche n'existait pas
            }
            Log.Write("Tâche automatique " + (enable ? "créée" : "retirée") + " : code " + code);
            if (code != 0) throw new InvalidOperationException("Windows a refusé de " + (enable ? "créer" : "retirer") + " la tâche planifiée (code " + code + ").");
        }

        // ───────────────────────── Export, raccourcis Windows ─────────────────────────

        public static string ExportCsv(List<DriverItem> items)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Pilotis");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "Pilotes " + DateTime.Now.ToString("yyyy-MM-dd HH'h'mm") + ".csv");
            Func<string, string> q = v => "\"" + (v ?? "").Replace("\"", "\"\"") + "\"";
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Composant;Type;Fournisseur;Version installée;Date;Version disponible;Source;État;Identifiant matériel");
            foreach (var i in items.OrderBy(x => x.Category).ThenBy(x => x.Name))
                sb.AppendLine(string.Join(";", new[] { q(i.Name), q(i.Category), q(i.Provider), q(i.CurrentVersion), q(i.CurrentDate), q(i.NewVersion), q(i.Source), q(i.StateText), q(i.HardwareIds.FirstOrDefault()) }));
            File.WriteAllText(file, sb.ToString(), new System.Text.UTF8Encoding(true));
            return file;
        }

        public static void Open(string target, string args = "")
        {
            Process.Start(new ProcessStartInfo(target, args) { UseShellExecute = true });
        }
    }

    public static class Native
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        /// <summary>Barre de titre sombre, teinte assortie au fond (Windows 11) et coins arrondis.</summary>
        public static void StyleTitleBar(IntPtr hwnd, byte r, byte g, byte b)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
                int color = r | (g << 8) | (b << 16);
                DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int));
                DwmSetWindowAttribute(hwnd, 34, ref color, sizeof(int));
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WINTRUST_FILE_INFO { public uint cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WINTRUST_DATA
        {
            public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData;
            public uint dwUIChoice; public uint fdwRevocationChecks; public uint dwUnionChoice; public IntPtr pFile;
            public uint dwStateAction; public IntPtr hWVTStateData; public IntPtr pwszURLReference;
            public uint dwProvFlags; public uint dwUIContext; public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = false)]
        static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref WINTRUST_DATA data);

        /// <summary>Vrai si la signature Authenticode du fichier est valide et remonte à une autorité reconnue par Windows.</summary>
        public static bool IsTrustedSignature(string path)
        {
            var fi = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)), pcwszFilePath = path };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
            try
            {
                Marshal.StructureToPtr(fi, pFile, false);
                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    dwUIChoice = 2,          // aucune fenêtre
                    fdwRevocationChecks = 0,
                    dwUnionChoice = 1,       // fichier
                    pFile = pFile,
                    dwStateAction = 0,
                    dwProvFlags = 0x00001000 // vérification de révocation sur le cache local
                };
                return WinVerifyTrust(IntPtr.Zero, new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"), ref data) == 0;
            }
            catch { return false; }
            finally { Marshal.DestroyStructure(pFile, typeof(WINTRUST_FILE_INFO)); Marshal.FreeHGlobal(pFile); }
        }

        public static string SignerOf(string path)
        {
            try { return X509Certificate.CreateFromSignedFile(path).Subject ?? ""; } catch { return ""; }
        }
    }
}
