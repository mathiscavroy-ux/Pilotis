using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Pilotis
{
    public partial class MainWindow : Window
    {
        enum Filtre { Tous, AFaire, Problemes, Ignores }

        static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
        static readonly bool SurWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        readonly Worker worker = new Worker();
        readonly HashSet<DriverItem> suivis = new HashSet<DriverItem>();
        readonly bool demo = Program.Demo;
        Settings reglages;
        List<HistoryEntry> historique;
        List<DriverItem> master = new List<DriverItem>();
        PcInfo pc = new PcInfo();
        Filtre filtre = Filtre.Tous;
        bool occupe, installation, analyse, analyseFaite;
        string etapeAnalyse = "";
        TaskCompletionSource<bool> dialogue;

        public MainWindow()
        {
            Store.ReadOnly = demo;
            reglages = Store.LoadSettings();
            historique = Store.LoadHistory();
            InitializeComponent();

            MiniMode.IsVisible = demo;
            OptDemarrage.IsChecked = reglages.ScanAtStart;
            OptFacultatifs.IsChecked = reglages.IncludeOptional;
            OptGeneriques.IsChecked = reglages.ShowGeneric;
            OptRestauration.IsChecked = reglages.RestorePoint;
            OptStudio.IsChecked = reglages.NvidiaStudio;
            OptPropre.IsChecked = reglages.NvidiaClean;
            OptAutoPilotes.IsChecked = reglages.AutoDrivers;
            OptAutoGpu.IsChecked = reglages.AutoIncludeGpu;
            OptAutoApp.IsChecked = reglages.AutoUpdateApp;
            VersionTexte.Text = "Pilotis " + Updater.CurrentText;
            if (Program.Auto) WindowState = WindowState.Minimized;
            AppliquerTeinte(reglages.Accent, false);
            Recherche.TextChanged += (s, e) => ReconstruireListe();

            Opened += async (s, e) =>
            {
                if (SurWindows)
                {
                    var h = TryGetPlatformHandle();
                    if (h != null) Native.StyleTitleBar(h.Handle, 0x0B, 0x0F, 0x1A);
                }
                // Fenêtre plus grande que l'écran (petit écran ou affichage agrandi à 125-150 %) : on l'ouvre en plein écran.
                try
                {
                    var ecran = Screens.ScreenFromWindow(this) ?? Screens.Primary;
                    if (ecran != null && Program.CaptureDir == null && !Program.Auto)
                    {
                        double lw = ecran.WorkingArea.Width / ecran.Scaling, lh = ecran.WorkingArea.Height / ecran.Scaling;
                        if (Width > lw - 8 || Height > lh - 40) WindowState = WindowState.Maximized;
                    }
                }
                catch { }
                if (Program.CaptureW > 0) { Width = Program.CaptureW; Height = Program.CaptureH; await Task.Delay(300); }
                ToutRafraichir();
                if (Program.CaptureDir != null) { await CapturerAsync(); return; }
                if (demo) { await AnalyserAsync(); return; }
                Updater.Cleanup();
                try { pc = await worker.Run(() => Engine.ReadPc()); AfficherPc(); } catch (Exception ex) { Log.Write("Lecture du PC : " + ex.Message); }
                if (reglages.AutoUpdateApp && await MajAppAsync(false)) return; // la nouvelle version prend le relais
                if (reglages.AutoDrivers) { try { await worker.Run(() => Engine.SetAutoTask(true)); } catch (Exception ex) { Log.Write("Tâche automatique : " + ex.Message); } }
                if (Program.Auto) { await AutoAsync(); return; }
                if (reglages.ScanAtStart) await AnalyserAsync();
                else Etat("Prêt. Lance une analyse quand tu veux.");
            };
            Closing += (s, e) =>
            {
                if (!installation) return;
                e.Cancel = true;
                Etat("Une installation est en cours : attends qu'elle se termine avant de fermer.");
            };
        }

        // ═════════════ Navigation ═════════════

        void Nav_Click(object sender, RoutedEventArgs e) { AfficherPage(sender as RadioButton); }

        void AfficherPage(RadioButton nav)
        {
            if (nav == null) return;
            nav.IsChecked = true;
            PageAccueil.IsVisible = nav == NavAccueil;
            PagePilotes.IsVisible = nav == NavPilotes;
            PageSauvegardes.IsVisible = nav == NavSauvegardes;
            PageOutils.IsVisible = nav == NavOutils;
            PageReglages.IsVisible = nav == NavReglages;
            if (nav == NavSauvegardes) _ = RafraichirSauvegardesAsync();
        }

        void VoirPilotes_Click(object sender, RoutedEventArgs e)
        {
            var univers = master.Where(DansUnivers).ToList();
            if (!univers.Any(AFaire) && univers.Any(EnErreur)) { ChoisirFiltre(Filtre.Problemes); ReconstruireListe(); }
            AfficherPage(NavPilotes);
        }

        // ═════════════ Comptes et affichage ═════════════

        bool DansUnivers(DriverItem i) { return !i.IsGeneric || i.State != DriverState.Ok || reglages.ShowGeneric; }
        bool AFaire(DriverItem i) { return !i.IsIgnored && (i.State == DriverState.Update || i.State == DriverState.Working); }
        bool EnErreur(DriverItem i) { return i.State == DriverState.Problem || i.State == DriverState.Failed; }

        bool Passe(DriverItem i)
        {
            switch (filtre)
            {
                case Filtre.AFaire: return !i.IsIgnored && (i.State == DriverState.Update || i.State == DriverState.Working || i.State == DriverState.Done || (i.State == DriverState.Failed && (i.WuUpdate != null || i.DownloadUrl != null)));
                case Filtre.Problemes: return EnErreur(i);
                case Filtre.Ignores: return i.IsIgnored;
                default: return true;
            }
        }

        static string Pluriel(int n, string un, string plusieurs) { return n + " " + (n > 1 ? plusieurs : un); }

        void Publier()
        {
            foreach (var i in master)
            {
                i.IsIgnored = reglages.Ignored.Contains(i.Key);
                if (i.IsIgnored) i.IsSelected = false;
                if (suivis.Add(i)) i.SelectionChanged += (s, e) => MajSelection();
            }
            ToutRafraichir();
        }

        void ToutRafraichir()
        {
            ReconstruireListe();
            MajAccueil();
            MajSelection();
            MajHistorique();
            MajIgnores();
        }

        void ReconstruireListe()
        {
            string q = (Recherche.Text ?? "").Trim();
            var univers = master.Where(DansUnivers).ToList();
            IEnumerable<DriverItem> vus = univers.Where(Passe);
            if (q != "") vus = vus.Where(i => (i.Name + " " + i.Provider + " " + i.Category).IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0);

            var lignes = new List<object>();
            if (filtre == Filtre.Tous && q == "")
            {
                // Regroupé par type de composant ; les groupes qui demandent une action passent devant.
                foreach (var g in vus.GroupBy(i => i.Category).OrderBy(g => g.Min(i => i.SortRank)).ThenBy(g => g.Key, StringComparer.CurrentCulture))
                {
                    lignes.Add(new GroupHeader { Title = g.Key, Count = g.Count().ToString() });
                    lignes.AddRange(g.OrderBy(i => i.SortRank).ThenBy(i => i.Name));
                }
            }
            else lignes.AddRange(vus.OrderBy(i => i.SortRank).ThenBy(i => i.Category).ThenBy(i => i.Name));
            ListePilotes.ItemsSource = lignes;

            int aFaire = univers.Count(AFaire), pb = univers.Count(EnErreur), ign = univers.Count(i => i.IsIgnored);
            PuceTous.Content = "Tous  " + univers.Count;
            PuceAFaire.Content = "À mettre à jour  " + aFaire;
            PuceProblemes.Content = "Problèmes  " + pb;
            PuceIgnores.Content = "Ignorés  " + ign;
            NavBadge.IsVisible = aFaire > 0;
            NavBadgeTexte.Text = aFaire.ToString();
            PilotesSousTitre.Text = !analyseFaite && univers.Count == 0 ? (analyse ? "Analyse en cours…" : "Lance une analyse pour voir tes composants.")
                : Pluriel(univers.Count, "composant", "composants") + (aFaire > 0 ? ", " + aFaire + " à mettre à jour" : ", tous à jour");

            bool vide = lignes.Count == 0;
            PilotesVide.IsVisible = vide;
            if (vide)
            {
                PilotesVideIcone.Data = Palette.Icon(q != "" ? "IcoLoupe" : filtre == Filtre.Tous ? "IcoRadar" : "IcoOk");
                PilotesVideTexte.Text = q != "" ? "Aucun composant ne correspond à « " + q + " »."
                    : analyse ? "Lecture des composants de ton PC…"
                    : !analyseFaite ? "Lance une analyse pour voir tes composants et leurs pilotes."
                    : filtre == Filtre.AFaire ? "Rien à mettre à jour : tes pilotes sont à jour."
                    : filtre == Filtre.Problemes ? "Aucun composant en erreur."
                    : filtre == Filtre.Ignores ? "Aucun pilote ignoré. Le menu à droite d'une ligne permet d'en ignorer un."
                    : "Aucun composant à afficher.";
            }
        }

        static readonly string[] OrdreTuiles = { "Carte graphique", "Audio", "Réseau", "Chipset et système", "Stockage", "USB", "Bluetooth", "Clavier et souris", "Processeur", "Écran" };

        void MajAccueil()
        {
            var univers = master.Where(DansUnivers).ToList();
            int total = univers.Count, aFaire = univers.Count(AFaire), pb = univers.Count(EnErreur);

            if (analyse)
            {
                Jauge.Regler(false, 0, true, Program.CaptureDir != null);
                JaugeNombre.Text = total > 0 ? total.ToString() : "…";
                JaugeLegende.Text = total > 0 ? "composants trouvés" : "lecture du PC";
                HeroTitre.Text = "Analyse en cours";
                HeroTexte.Text = etapeAnalyse;
            }
            else if (!analyseFaite)
            {
                Jauge.Regler(false, 0, false);
                JaugeNombre.Text = "–"; JaugeLegende.Text = "pas encore analysé";
                HeroTitre.Text = "Prêt à analyser ton PC";
                HeroTexte.Text = "Pilotis lit tes composants, puis cherche les pilotes officiels chez Microsoft, NVIDIA et AMD.";
            }
            else
            {
                Jauge.Regler(true, total == 0 ? 1 : (double)(total - aFaire - pb) / total, false, Program.CaptureDir != null);
                if (aFaire > 0)
                {
                    JaugeNombre.Text = aFaire.ToString();
                    JaugeLegende.Text = aFaire == 1 ? "pilote à mettre à jour" : "pilotes à mettre à jour";
                    HeroTitre.Text = aFaire == 1 ? "1 pilote à mettre à jour" : aFaire + " pilotes à mettre à jour";
                    HeroTexte.Text = Pluriel(total - aFaire - pb, "autre pilote est déjà à jour", "autres pilotes sont déjà à jour") + ". "
                        + (reglages.RestorePoint ? "Un point de restauration sera créé avant l'installation." : "Aucun point de restauration ne sera créé (réglage désactivé).");
                }
                else if (pb > 0)
                {
                    JaugeNombre.Text = pb.ToString();
                    JaugeLegende.Text = pb == 1 ? "composant en erreur" : "composants en erreur";
                    HeroTitre.Text = pb == 1 ? "1 composant en erreur" : pb + " composants en erreur";
                    HeroTexte.Text = "Tous les pilotes sont à jour, mais Windows signale un souci sur " + (pb == 1 ? "un composant" : pb + " composants") + ". Ouvre le menu à droite de la ligne pour voir le détail et tenter une réparation.";
                }
                else
                {
                    JaugeNombre.Text = total.ToString();
                    JaugeLegende.Text = "pilotes, tous à jour";
                    HeroTitre.Text = "Tout est à jour";
                    HeroTexte.Text = Pluriel(total, "pilote vérifié", "pilotes vérifiés") + ", aucun plus récent chez Microsoft, NVIDIA ou AMD.";
                }
            }
            HeroAnalyser.IsVisible = !analyse && !(analyseFaite && aFaire > 0);
            HeroAnalyser.IsEnabled = !occupe;
            HeroInstaller.IsVisible = analyseFaite && aFaire > 0;
            HeroInstaller.IsEnabled = !occupe;
            HeroInstallerTexte.Text = installation ? "Mise à jour en cours…" : "Tout mettre à jour (" + aFaire + ")";
            HeroVoir.IsVisible = analyseFaite && !analyse;
            HeroVoir.Content = analyseFaite && aFaire == 0 && pb > 0 ? (pb == 1 ? "Voir le problème" : "Voir les problèmes") : "Voir les pilotes";
            BoutonReanalyser.IsEnabled = !occupe;

            AccueilSousTitre.Text = analyse ? "Analyse en cours…"
                : reglages.LastScan.HasValue ? "Dernière analyse : " + QuandTexte(reglages.LastScan.Value)
                : "Aucune analyse pour l'instant";

            var tuiles = new List<CategoryTile>();
            foreach (var g in univers.GroupBy(i => i.Category)
                         .OrderBy(g => { int k = Array.IndexOf(OrdreTuiles, g.Key); return k < 0 ? 99 : k; }).ThenBy(g => g.Key).Take(8))
            {
                int n = g.Count(), m = g.Count(AFaire), p = g.Count(EnErreur);
                tuiles.Add(new CategoryTile
                {
                    Name = g.Key, Icon = Palette.Icon(Palette.IconKeyFor(g.Key)),
                    Summary = p > 0 ? Pluriel(p, "problème", "problèmes") : m > 0 ? m + " à mettre à jour" : Pluriel(n, "pilote à jour", "pilotes à jour"),
                    Brush = p > 0 ? Palette.Corail : m > 0 ? Palette.Accent : Palette.Menthe,
                    Fond = p > 0 ? Palette.CorailFond : m > 0 ? Palette.AccentFond : Palette.MentheFond
                });
            }
            Tuiles.ItemsSource = tuiles;
        }

        static string QuandTexte(DateTime d)
        {
            if (d.Date == DateTime.Today) return "aujourd'hui à " + d.ToString("HH'h'mm");
            if (d.Date == DateTime.Today.AddDays(-1)) return "hier à " + d.ToString("HH'h'mm");
            return "le " + d.ToString("d MMMM yyyy", Fr);
        }

        void MajSelection()
        {
            var choisis = master.Where(i => i.IsSelected && i.CanSelect).ToList();
            int n = choisis.Count;
            BoutonInstallerTexte.Text = installation ? "Mise à jour en cours…" : n > 0 ? "Mettre à jour (" + n + ")" : "Mettre à jour";
            BoutonInstaller.IsEnabled = n > 0 && !occupe;
            SelectionTexte.Text = n == 0 ? "Aucun pilote sélectionné" : Pluriel(n, "pilote sélectionné", "pilotes sélectionnés") + " : " + string.Join(", ", choisis.Take(3).Select(i => i.Name)) + (n > 3 ? "…" : "");
            var cochables = master.Where(i => i.CanSelect && DansUnivers(i)).ToList();
            CaseTout.IsEnabled = cochables.Count > 0 && !occupe;
            CaseTout.IsChecked = cochables.Count > 0 && cochables.All(i => i.IsSelected);
        }

        void MajHistorique()
        {
            var recents = historique.OrderByDescending(h => h.When).ToList();
            ListeHisto.ItemsSource = recents;
            HistoVide.IsVisible = recents.Count == 0;
            AccueilHisto.ItemsSource = recents.Take(4).ToList();
            AccueilHistoVide.IsVisible = recents.Count == 0;
        }

        void MajIgnores()
        {
            int n = reglages.Ignored.Count;
            IgnoresTexte.Text = n == 0 ? "Aucun pilote ignoré. Pour en ignorer un, ouvre le menu à droite de sa ligne dans la page Pilotes."
                : Pluriel(n, "pilote ignoré", "pilotes ignorés") + " : Pilotis ne propose plus leur mise à jour.";
            BoutonRetablir.IsEnabled = n > 0;
        }

        void Filtre_Click(object sender, RoutedEventArgs e)
        {
            filtre = sender == PuceAFaire ? Filtre.AFaire : sender == PuceProblemes ? Filtre.Problemes : sender == PuceIgnores ? Filtre.Ignores : Filtre.Tous;
            ReconstruireListe();
            DefilementPilotes.Offset = default(Vector);
        }

        void ChoisirFiltre(Filtre f)
        {
            filtre = f;
            (f == Filtre.AFaire ? PuceAFaire : f == Filtre.Problemes ? PuceProblemes : f == Filtre.Ignores ? PuceIgnores : PuceTous).IsChecked = true;
        }

        void Tout_Click(object sender, RoutedEventArgs e)
        {
            bool v = CaseTout.IsChecked == true;
            foreach (var i in master.Where(i => i.CanSelect && DansUnivers(i))) i.IsSelected = v;
            MajSelection();
        }

        void Etat(string s) { Statut.Text = s; }

        void Occuper(bool v, bool indetermine = true)
        {
            occupe = v;
            BoutonSauvegarder.IsEnabled = !v;
            Avancement.IsIndeterminate = v && indetermine;
            Avancement.Value = 0;
            Avancement.IsVisible = v;
            MajSelection();
            MajAccueil();
        }

        void AfficherPc()
        {
            string nom = string.IsNullOrWhiteSpace(pc.Model) ? Environment.MachineName : pc.Model;
            InfoPc.Text = nom; MiniPc.Text = nom;
            InfoWindows.Text = pc.Windows; MiniWindows.Text = pc.Windows;
            InfoCpu.Text = string.IsNullOrWhiteSpace(pc.Cpu) ? "Non identifié" : pc.Cpu;
            InfoGpu.Text = string.IsNullOrWhiteSpace(pc.Gpu) ? "Non identifiée" : pc.Gpu;
        }

        // ═════════════ Dialogue ═════════════

        Task<bool> Demander(string titre, string texte, string oui, string non = "Annuler")
        {
            DialogueTitre.Text = titre; DialogueTexte.Text = texte;
            DialogueOui.Content = oui;
            DialogueNon.Content = non; DialogueNon.IsVisible = non != null;
            Voile.IsVisible = true;
            DialogueOui.Focus();
            dialogue = new TaskCompletionSource<bool>();
            return dialogue.Task;
        }
        Task Informer(string titre, string texte) { return Demander(titre, texte, "Compris", null); }
        void FermerDialogue(bool r) { Voile.IsVisible = false; var d = dialogue; dialogue = null; if (d != null) d.TrySetResult(r); }
        void DialogueOui_Click(object sender, RoutedEventArgs e) { FermerDialogue(true); }
        void DialogueNon_Click(object sender, RoutedEventArgs e) { FermerDialogue(false); }

        // ═════════════ Analyse ═════════════

        async void Analyser_Click(object sender, RoutedEventArgs e) { await AnalyserAsync(); }

        void Etape(string s) { etapeAnalyse = s; Etat(s); MajAccueil(); }

        async Task AnalyserAsync(string variante = "")
        {
            if (occupe) return;
            analyse = true; analyseFaite = false;
            master = new List<DriverItem>();
            BandeauRedemarrage.IsVisible = false;
            ChoisirFiltre(Filtre.Tous);
            etapeAnalyse = "Lecture des composants de ton PC…";
            Occuper(true);
            Publier();
            var notes = new List<string>();
            try
            {
                if (demo) { await DemoAsync(variante); return; }

                Etape("Lecture des composants de ton PC…");
                pc = await worker.Run(() => Engine.ReadPc());
                AfficherPc();
                master = await worker.Run(() => Engine.ReadDevices());
                Publier();

                Etape("Recherche des pilotes dans le catalogue de Microsoft, ça peut prendre une minute…");
                try
                {
                    bool facultatifs = reglages.IncludeOptional;
                    var trouves = await worker.Run(() => Engine.SearchCatalog(facultatifs));
                    Engine.ApplyCatalog(master, trouves);
                    Publier();
                }
                catch (Exception ex)
                {
                    Log.Write("Catalogue : " + ex);
                    notes.Add(Engine.Explain(ex));
                }

                if (pc.Gpu.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Etape("Recherche du dernier pilote graphique sur nvidia.com…");
                    try
                    {
                        bool studio = reglages.NvidiaStudio;
                        var nv = await worker.Run(() => Engine.CheckNvidia(pc, studio));
                        Engine.ApplyNvidia(master, nv);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("NVIDIA : " + ex);
                        notes.Add("nvidia.com n'a pas répondu : le pilote graphique n'a pas pu être vérifié.");
                    }
                }
                if ((pc.Cpu + " " + pc.Gpu).IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 || pc.Gpu.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Etape("Recherche des derniers pilotes sur amd.com…");
                    try
                    {
                        var amd = await worker.Run(() => Engine.CheckAmd(pc));
                        Engine.ApplyAmd(master, amd);
                    }
                    catch (Exception ex)
                    {
                        Log.Write("AMD : " + ex);
                        notes.Add("amd.com n'a pas répondu : les pilotes AMD n'ont été vérifiés que dans le catalogue de Microsoft.");
                    }
                }
                Conclure(notes);
            }
            catch (Exception ex)
            {
                Log.Write("Analyse : " + ex);
                analyse = false;
                Etat("L'analyse s'est arrêtée : " + ex.Message);
            }
            finally
            {
                analyse = false;
                Occuper(false);
                ToutRafraichir();
            }
        }

        void Conclure(List<string> notes)
        {
            analyse = false; analyseFaite = true;
            reglages.LastScan = DateTime.Now;
            Store.Save(reglages);
            Publier();
            int n = master.Count(AFaire);
            ChoisirFiltre(n > 0 ? Filtre.AFaire : Filtre.Tous);
            string s = n == 0 ? "Analyse terminée : aucun pilote plus récent n'a été trouvé."
                     : n == 1 ? "Analyse terminée : 1 pilote à mettre à jour."
                     : "Analyse terminée : " + n + " pilotes à mettre à jour.";
            if (notes.Count > 0) s = (n == 0 ? "Analyse incomplète. " : s + " ") + string.Join(" ", notes);
            Etat(s);
        }

        // ═════════════ Installation ═════════════

        async void ToutMettreAJour_Click(object sender, RoutedEventArgs e)
        {
            foreach (var i in master.Where(i => i.CanSelect && DansUnivers(i))) i.IsSelected = true;
            await InstallerAsync();
        }

        async void Installer_Click(object sender, RoutedEventArgs e) { await InstallerAsync(); }

        int derniersInstalles, derniersEchecs;

        async Task InstallerAsync(bool confirmer = true)
        {
            derniersInstalles = 0; derniersEchecs = 0;
            var aFaire = master.Where(i => i.IsSelected && i.CanSelect).ToList();
            if (aFaire.Count == 0 || occupe) return;

            string liste = string.Join("\n", aFaire.Select(i => "•  " + i.Name + (i.HasNew ? "  (" + i.NewVersion + ")" : "")));
            bool nvidia = aFaire.Any(i => i.Vendor == "nvidia" || i.Vendor == "amd-radeon");
            if (confirmer && !await Demander(aFaire.Count == 1 ? "Mettre à jour ce pilote ?" : "Mettre à jour " + aFaire.Count + " pilotes ?",
                    liste + "\n\n" + (reglages.RestorePoint ? "Un point de restauration est créé avant. " : "")
                    + (nvidia ? "L'écran peut clignoter pendant l'installation du pilote graphique. " : "") + "Ne ferme pas Pilotis pendant l'installation.",
                    "Mettre à jour")) return;

            installation = true;
            Occuper(true, false);
            AfficherPage(NavPilotes);
            ChoisirFiltre(Filtre.AFaire); ReconstruireListe();
            int ok = 0, ko = 0; bool redemarrer = false; string avert = null;
            try
            {
                if (!demo && reglages.RestorePoint)
                {
                    Etat("Création du point de restauration…");
                    Avancement.IsIndeterminate = true;
                    avert = await worker.Run(() => Engine.CreateRestorePoint());
                    Avancement.IsIndeterminate = false;
                }

                int n = 0;
                foreach (var it in aFaire)
                {
                    n++;
                    int rang = n;
                    string avant = it.CurrentVersion;
                    it.State = DriverState.Working; it.Progress = -1; it.IsBusy = true;
                    Action<string> etape = s => Dispatcher.UIThread.Post(() =>
                    {
                        it.StateText = s + "…";
                        Etat(rang + " sur " + aFaire.Count + " : " + it.Name + ", " + s.ToLower(Fr));
                    });
                    Action<double> avance = p => Dispatcher.UIThread.Post(() => it.Progress = p);

                    Engine.InstallOutcome r;
                    try
                    {
                        bool propre = reglages.NvidiaClean;
                        if (demo) r = await SimulerAsync(it, etape);
                        else if (it.DownloadUrl != null) r = await worker.Run(() => Engine.InstallFromVendor(it, etape, avance, propre));
                        else r = await worker.Run(() => Engine.InstallFromCatalog(it, etape));
                    }
                    catch (Exception ex)
                    {
                        Log.Write("Installation " + it.Name + " : " + ex);
                        r = new Engine.InstallOutcome { Message = it.DownloadUrl != null ? "Téléchargement ou installation impossible : " + ex.Message : Engine.Explain(ex) };
                    }

                    it.IsBusy = false; it.IsSelected = false;
                    if (r.Ok)
                    {
                        ok++; redemarrer |= r.Reboot;
                        it.StateText = r.Reboot ? "Redémarrage requis" : "Mis à jour";
                        it.State = DriverState.Done;
                    }
                    else
                    {
                        ko++;
                        it.StateText = "Échec : " + r.Message;
                        it.State = DriverState.Failed;
                    }
                    Log.Write((r.Ok ? "OK    " : "ÉCHEC ") + it.Name + " " + it.NewVersion + " " + r.Message);
                    historique.Add(new HistoryEntry { When = DateTime.Now, Name = it.Name, From = avant, To = it.NewVersion, Ok = r.Ok, Note = r.Message });
                    Avancement.Value = n * 100.0 / aFaire.Count;
                }
                Store.Save(historique);
            }
            finally
            {
                installation = false;
                Occuper(false);
                ToutRafraichir();
            }

            derniersInstalles = ok; derniersEchecs = ko;
            string bilan = ok == 0 ? "Aucun pilote n'a pu être installé." : ok == 1 ? "1 pilote mis à jour." : ok + " pilotes mis à jour.";
            if (ko > 0) bilan += " " + Pluriel(ko, "échec", "échecs") + " : survole la pastille d'état pour voir la raison.";
            if (avert != null) bilan += " " + avert;
            Etat(bilan);
            if (redemarrer) BandeauRedemarrage.IsVisible = true;
        }

        // ═════════════ Automatique : pilotes chaque semaine, et mise à jour de Pilotis ═════════════

        static bool EstGraphique(DriverItem i)
        {
            return i.Vendor == "nvidia" || i.Vendor == "amd-radeon" || string.Equals(i.DeviceClass, "DISPLAY", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Passage automatique lancé par la tâche planifiée : analyse, installe, puis se ferme s'il n'y a rien à montrer.</summary>
        async Task AutoAsync()
        {
            Log.Write("Passage automatique");
            await AnalyserAsync();
            foreach (var i in master) i.IsSelected = i.CanSelect && DansUnivers(i) && (reglages.AutoIncludeGpu || !EstGraphique(i));
            bool aInstaller = master.Any(i => i.IsSelected && i.CanSelect);
            if (aInstaller) await InstallerAsync(false);
            reglages.LastAuto = DateTime.Now;
            Store.Save(reglages);
            if (derniersInstalles == 0 && derniersEchecs == 0) { Close(); return; }
            // Quelque chose a été installé (ou a échoué) : on montre le résultat.
            WindowState = WindowState.Maximized;
            Activate();
            Etat("Passage automatique : " + Pluriel(derniersInstalles, "pilote installé", "pilotes installés") + (derniersEchecs > 0 ? ", " + Pluriel(derniersEchecs, "échec", "échecs") : "") + ".");
        }

        async void AutoPilotes_Click(object sender, RoutedEventArgs e)
        {
            bool actif = OptAutoPilotes.IsChecked == true;
            if (!demo)
            {
                try { await worker.Run(() => Engine.SetAutoTask(actif)); }
                catch (Exception ex)
                {
                    OptAutoPilotes.IsChecked = reglages.AutoDrivers;
                    Etat(ex.Message);
                    return;
                }
            }
            reglages.AutoDrivers = actif;
            if (actif && !reglages.LastAuto.HasValue) reglages.LastAuto = DateTime.Now; // premier passage dans une semaine
            Store.Save(reglages);
            Etat(actif ? "Mises à jour automatiques activées : prochain passage dans une semaine, à l'ouverture de ta session." : "Mises à jour automatiques désactivées.");
        }

        async void MajApp_Click(object sender, RoutedEventArgs e) { await MajAppAsync(true); }

        /// <summary>Cherche une nouvelle version de Pilotis. Renvoie vrai si elle a été installée et relancée (cette fenêtre se ferme).</summary>
        async Task<bool> MajAppAsync(bool manuel)
        {
            if (occupe) return false;
            if (demo) { if (manuel) Etat("Démonstration : pas de mise à jour de Pilotis."); return false; }
            Updater.Release rel;
            try
            {
                if (manuel) Etat("Recherche d'une nouvelle version de Pilotis…");
                rel = await Task.Run(() => Updater.Check());
            }
            catch (Exception ex)
            {
                Log.Write("Mise à jour de Pilotis : " + ex.Message);
                if (manuel) Etat("Impossible de vérifier les mises à jour de Pilotis : " + ex.Message);
                return false;
            }
            if (rel == null || rel.Version.CompareTo(Updater.Current) <= 0)
            {
                if (manuel) Etat(rel == null ? "Aucune version publiée pour l'instant : tu as la " + Updater.CurrentText + "." : "Pilotis est à jour (version " + Updater.CurrentText + ").");
                return false;
            }
            if (manuel && !await Demander("Pilotis " + rel.Version.ToString(3) + " est disponible",
                    "Tu as la version " + Updater.CurrentText + "." + (string.IsNullOrWhiteSpace(rel.Notes) ? "" : "\n\n" + rel.Notes.Trim()) + "\n\nPilotis se télécharge, se remplace et redémarre tout seul.", "Mettre à jour")) return false;

            Occuper(true, false);
            Etat("Téléchargement de Pilotis " + rel.Version.ToString(3) + "…");
            try
            {
                await Task.Run(() => Updater.Download(rel, p => Dispatcher.UIThread.Post(() => Avancement.Value = p)));
                Updater.Apply(Program.Auto ? "--auto" : "");
            }
            catch (Exception ex)
            {
                Log.Write("Mise à jour de Pilotis : " + ex);
                Occuper(false);
                Etat("La mise à jour de Pilotis a échoué : " + ex.Message);
                return false;
            }
            Close();
            return true;
        }

        async void Redemarrer_Click(object sender, RoutedEventArgs e)
        {
            if (!await Demander("Redémarrer le PC maintenant ?", "Enregistre ton travail avant : toutes les applications vont se fermer.", "Redémarrer")) return;
            if (demo) { Etat("Démonstration : le PC n'est pas redémarré."); return; }
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5") { UseShellExecute = false, CreateNoWindow = true }); }
            catch (Exception ex) { Etat("Redémarrage impossible : " + ex.Message); }
        }

        // ═════════════ Menu d'une ligne ═════════════

        static DriverItem Ligne(object sender) { var c = sender as Control; return c == null ? null : c.DataContext as DriverItem; }

        async void Details_Click(object sender, RoutedEventArgs e)
        {
            var i = Ligne(sender); if (i == null) return;
            var l = new List<string>
            {
                "Type : " + i.Category,
                "Fournisseur : " + (string.IsNullOrEmpty(i.Provider) ? "inconnu" : i.Provider),
                "Version installée : " + (string.IsNullOrEmpty(i.CurrentVersion) ? "aucune" : i.CurrentVersion) + (string.IsNullOrEmpty(i.CurrentDate) ? "" : " du " + i.CurrentDate),
            };
            if (i.HasNew) l.Add("Version disponible : " + i.NewVersion + (string.IsNullOrEmpty(i.NewDate) ? "" : " du " + i.NewDate) + " (" + i.SourceLine + ")");
            if (!string.IsNullOrEmpty(i.InfName)) l.Add("Fichier du pilote : " + i.InfName);
            l.Add("État : " + i.StateText);
            if (i.State == DriverState.Problem && !string.IsNullOrEmpty(i.Advice)) l.Add("\n" + i.Advice);
            if (i.HardwareIds.Count > 0) l.Add("\nIdentifiant matériel :\n" + i.HardwareIds.First());
            await Informer(i.Name, string.Join("\n", l));
        }

        void Ignorer_Click(object sender, RoutedEventArgs e) { BasculerIgnorer(Ligne(sender)); }

        void BasculerIgnorer(DriverItem i)
        {
            if (i == null) return;
            if (reglages.Ignored.Contains(i.Key)) reglages.Ignored.Remove(i.Key); else reglages.Ignored.Add(i.Key);
            Store.Save(reglages);
            Publier();
            Etat(i.IsIgnored ? "« " + i.Name + " » est ignoré : sa mise à jour n'est plus proposée." : "« " + i.Name + " » n'est plus ignoré.");
        }

        async void Reparer_Click(object sender, RoutedEventArgs e) { await ReparerAsync(Ligne(sender), false); }
        async void Reinstaller_Click(object sender, RoutedEventArgs e) { await ReparerAsync(Ligne(sender), true); }

        async Task ReparerAsync(DriverItem i, bool reinstaller)
        {
            if (i == null || occupe || i.DeviceIds.Count == 0) return;
            string id = i.DeviceIds.First();
            if (reinstaller && !await Demander("Désinstaller ce composant ?",
                    i.Name + "\n\nWindows le retire puis le détecte à nouveau, avec un pilote propre. S'il s'agit d'un appareil Bluetooth, il faudra peut-être l'appairer une nouvelle fois ensuite.", "Désinstaller")) return;
            Occuper(true);
            Etat(reinstaller ? "Désinstallation puis nouvelle détection de « " + i.Name + " »…" : "Redémarrage de « " + i.Name + " »…");
            try
            {
                int code;
                if (demo) { await Task.Delay(1400); code = reinstaller ? 0 : i.ProblemCode; }
                else code = reinstaller ? await worker.Run(() => Engine.ReinstallDevice(id)) : await worker.Run(() => Engine.RestartDevice(id));

                if (code == 0)
                {
                    i.ProblemCode = 0; i.StateText = "À jour"; i.State = DriverState.Ok;
                    Etat("« " + i.Name + " » fonctionne à nouveau.");
                }
                else if (code < 0)
                {
                    master.Remove(i);
                    Etat("« " + i.Name + " » a été retiré : Windows ne le détecte plus. S'il s'agit d'un appareil Bluetooth, appaire-le à nouveau.");
                }
                else
                {
                    i.ProblemCode = code; Engine.DescribeProblem(i); i.State = DriverState.Problem;
                    Etat(reinstaller ? "Windows a réinstallé « " + i.Name + " » mais il est toujours en erreur (code " + code + ")."
                                     : "« " + i.Name + " » est toujours en erreur (code " + code + "). Essaie de le désinstaller depuis le même menu.");
                }
            }
            catch (Exception ex) { Log.Write("Réparation : " + ex); Etat("Réparation impossible : " + ex.Message); }
            finally { Occuper(false); ToutRafraichir(); }
        }

        async void CopierId_Click(object sender, RoutedEventArgs e)
        {
            var i = Ligne(sender); if (i == null) return;
            string id = i.HardwareIds.FirstOrDefault();
            if (id == null) { Etat("Ce composant n'a pas d'identifiant matériel connu."); return; }
            try { await Clipboard.SetTextAsync(id); Etat("Identifiant copié : " + id); } catch { Etat("Copie impossible."); }
        }

        // ═════════════ Sauvegardes ═════════════

        async Task RafraichirSauvegardesAsync()
        {
            List<BackupEntry> l;
            if (demo) l = sauvegardesDemo;
            else { try { l = await Task.Run(() => Engine.ListBackups()); } catch { l = new List<BackupEntry>(); } }
            ListeSauvegardes.ItemsSource = l;
            SauvegardesVide.IsVisible = l.Count == 0;
        }

        readonly List<BackupEntry> sauvegardesDemo = new List<BackupEntry>
        {
            new BackupEntry { Path = "demo1", Title = "Sauvegarde du 12 décembre 2026 à 21h04", Detail = "63 pilotes, 2,4 Go" },
            new BackupEntry { Path = "demo2", Title = "Sauvegarde du 2 novembre 2026 à 17h36", Detail = "61 pilotes, 2,2 Go" },
        };

        async void Sauvegarder_Click(object sender, RoutedEventArgs e)
        {
            if (occupe) return;
            Occuper(true);
            Etat("Sauvegarde des pilotes installés, ça peut prendre quelques minutes…");
            try
            {
                if (demo)
                {
                    await Task.Delay(1500);
                    sauvegardesDemo.Insert(0, new BackupEntry { Path = "demo" + DateTime.Now.Ticks, Title = "Sauvegarde du " + DateTime.Now.ToString("d MMMM yyyy 'à' HH'h'mm", Fr), Detail = "63 pilotes, 2,4 Go" });
                    Etat("Démonstration : sauvegarde fictive ajoutée.");
                }
                else
                {
                    int nb = 0;
                    string dest = await worker.Run(() => Engine.BackupDrivers(out nb));
                    Etat(Pluriel(nb, "pilote sauvegardé", "pilotes sauvegardés") + " dans " + dest);
                }
            }
            catch (Exception ex)
            {
                Log.Write("Sauvegarde : " + ex);
                Etat("Sauvegarde impossible : " + ex.Message);
            }
            finally { Occuper(false); }
            await RafraichirSauvegardesAsync();
        }

        static BackupEntry Sauvegarde(object sender) { var c = sender as Control; return c == null ? null : c.DataContext as BackupEntry; }

        async void Restaurer_Click(object sender, RoutedEventArgs e)
        {
            var b = Sauvegarde(sender); if (b == null || occupe) return;
            if (!await Demander("Restaurer cette sauvegarde ?", b.Title + "\n" + b.Detail + "\n\nTous les pilotes de cette sauvegarde sont réinstallés. Windows garde de lui-même le pilote le plus adapté à chaque composant.", "Restaurer")) return;
            Occuper(true);
            Etat("Restauration des pilotes en cours…");
            try
            {
                if (demo) { await Task.Delay(1500); Etat("Démonstration : rien n'a été restauré."); }
                else
                {
                    bool redemarrer = await worker.Run(() => Engine.RestoreBackup(b.Path));
                    Etat("Restauration terminée.");
                    if (redemarrer) BandeauRedemarrage.IsVisible = true;
                }
            }
            catch (Exception ex) { Log.Write("Restauration : " + ex); Etat("Restauration impossible : " + ex.Message); }
            finally { Occuper(false); }
        }

        void OuvrirSauvegarde_Click(object sender, RoutedEventArgs e)
        {
            var b = Sauvegarde(sender); if (b == null) return;
            if (demo) { Etat("Démonstration : pas de dossier réel."); return; }
            try { Engine.Open(b.Path); } catch (Exception ex) { Etat("Ouverture impossible : " + ex.Message); }
        }

        async void SupprimerSauvegarde_Click(object sender, RoutedEventArgs e)
        {
            var b = Sauvegarde(sender); if (b == null || occupe) return;
            if (!await Demander("Supprimer cette sauvegarde ?", b.Title + "\n" + b.Detail + "\n\nLe dossier est supprimé définitivement.", "Supprimer")) return;
            try
            {
                if (demo) sauvegardesDemo.Remove(b); else await Task.Run(() => Engine.DeleteBackup(b.Path));
                Etat("Sauvegarde supprimée.");
            }
            catch (Exception ex) { Etat("Suppression impossible : " + ex.Message); }
            await RafraichirSauvegardesAsync();
        }

        // ═════════════ Outils ═════════════

        async void Nettoyer_Click(object sender, RoutedEventArgs e)
        {
            if (occupe) return;
            Occuper(true);
            Etat("Recherche des anciens pilotes que Windows garde en double…");
            List<OldPackage> vieux = null;
            try
            {
                if (demo)
                {
                    await Task.Delay(900);
                    vieux = new List<OldPackage>
                    {
                        new OldPackage { Oem = "oem41.inf", Inf = "nv_dispi.inf", Provider = "NVIDIA", Version = "31.0.15.3623", Size = 1180L << 20 },
                        new OldPackage { Oem = "oem23.inf", Inf = "nv_dispi.inf", Provider = "NVIDIA", Version = "31.0.15.2849", Size = 1104L << 20 },
                        new OldPackage { Oem = "oem17.inf", Inf = "hdxrt.inf", Provider = "Realtek", Version = "6.0.9107.1", Size = 212L << 20 },
                        new OldPackage { Oem = "oem9.inf", Inf = "netwtw08.inf", Provider = "Intel", Version = "22.190.0.4", Size = 58L << 20 },
                    };
                }
                else vieux = await worker.Run(() => Engine.FindOldPackages());
            }
            catch (Exception ex) { Log.Write("Nettoyage : " + ex); Etat("Recherche impossible : " + ex.Message); }
            finally { Occuper(false); }
            if (vieux == null) return;
            if (vieux.Count == 0) { Etat("Rien à nettoyer : aucun ancien pilote en double."); await Informer("Rien à nettoyer", "Windows ne garde aucune ancienne version de pilote inutilisée."); return; }

            long total = vieux.Sum(v => v.Size);
            Etat(Pluriel(vieux.Count, "ancien pilote trouvé", "anciens pilotes trouvés") + ", " + Engine.FormatSize(total) + " à libérer.");
            string liste = string.Join("\n", vieux.OrderByDescending(v => v.Size).Take(12).Select(v => "•  " + v.Inf + "  " + v.Version + "  (" + v.Provider + ", " + Engine.FormatSize(v.Size) + ")"))
                         + (vieux.Count > 12 ? "\n…et " + (vieux.Count - 12) + " autres" : "");
            if (!await Demander("Supprimer " + Pluriel(vieux.Count, "ancien pilote", "anciens pilotes") + " ?",
                    Engine.FormatSize(total) + " à libérer. Ce sont d'anciennes versions remplacées par une plus récente et qu'aucun composant n'utilise.\n\n" + liste
                    + "\n\nAprès ça, revenir à ces anciennes versions depuis le Gestionnaire de périphériques ne sera plus possible.", "Supprimer")) return;

            Occuper(true);
            Etat("Suppression des anciens pilotes…");
            try
            {
                if (demo) { await Task.Delay(1200); Etat("Démonstration : rien n'a été supprimé."); }
                else
                {
                    long libere = 0;
                    int n = await worker.Run(() => Engine.DeletePackages(vieux, out libere));
                    Etat(Pluriel(n, "ancien pilote supprimé", "anciens pilotes supprimés") + ", " + Engine.FormatSize(libere) + " libérés."
                        + (n < vieux.Count ? " Windows a gardé les " + (vieux.Count - n) + " autres, encore utilisés." : ""));
                }
            }
            catch (Exception ex) { Log.Write("Nettoyage : " + ex); Etat("Nettoyage interrompu : " + ex.Message); }
            finally { Occuper(false); }
        }

        async void PointRestauration_Click(object sender, RoutedEventArgs e)
        {
            if (occupe) return;
            Occuper(true);
            Etat("Création du point de restauration…");
            try
            {
                if (demo) { await Task.Delay(1000); Etat("Démonstration : aucun point de restauration créé."); return; }
                string avert = await worker.Run(() => Engine.CreateRestorePoint());
                Etat(avert ?? "Point de restauration créé.");
            }
            catch (Exception ex) { Etat("Point de restauration impossible : " + ex.Message); }
            finally { Occuper(false); }
        }

        void Exporter_Click(object sender, RoutedEventArgs e)
        {
            var liste = master.Where(DansUnivers).ToList();
            if (liste.Count == 0) { Etat("Rien à exporter : lance d'abord une analyse."); return; }
            if (demo) { Etat("Démonstration : aucun fichier écrit."); return; }
            try
            {
                string f = Engine.ExportCsv(liste);
                Etat("Liste exportée : " + f);
                Engine.Open("explorer.exe", "/select,\"" + f + "\"");
            }
            catch (Exception ex) { Etat("Export impossible : " + ex.Message); }
        }

        void Raccourci_Click(object sender, RoutedEventArgs e)
        {
            string cible = (sender as Button)?.Tag as string;
            if (cible == null) return;
            if (!SurWindows) { Etat("Raccourci Windows : " + cible); return; }
            try { Engine.Open(cible); } catch (Exception ex) { Etat("Ouverture impossible : " + ex.Message); }
        }

        void Journal_Click(object sender, RoutedEventArgs e)
        {
            string f = Path.Combine(Log.Dir, "pilotis.log");
            if (!File.Exists(f)) { Etat("Le journal est encore vide."); return; }
            try { Engine.Open(f); } catch (Exception ex) { Etat("Ouverture impossible : " + ex.Message); }
        }

        // ═════════════ Réglages ═════════════

        void Reglage_Click(object sender, RoutedEventArgs e)
        {
            reglages.ScanAtStart = OptDemarrage.IsChecked == true;
            reglages.IncludeOptional = OptFacultatifs.IsChecked == true;
            reglages.ShowGeneric = OptGeneriques.IsChecked == true;
            reglages.RestorePoint = OptRestauration.IsChecked == true;
            reglages.NvidiaStudio = OptStudio.IsChecked == true;
            reglages.NvidiaClean = OptPropre.IsChecked == true;
            reglages.AutoIncludeGpu = OptAutoGpu.IsChecked == true;
            reglages.AutoUpdateApp = OptAutoApp.IsChecked == true;
            Store.Save(reglages);
            ToutRafraichir();
            if (sender == OptFacultatifs || sender == OptStudio) Etat("Réglage enregistré : il s'appliquera à la prochaine analyse.");
            else Etat("Réglage enregistré.");
        }

        void RetablirIgnores_Click(object sender, RoutedEventArgs e)
        {
            reglages.Ignored.Clear();
            Store.Save(reglages);
            Publier();
            Etat("Plus aucun pilote ignoré.");
        }

        void Teinte_Click(object sender, RoutedEventArgs e)
        {
            string t = (sender as RadioButton)?.Tag as string;
            if (t == null) return;
            reglages.Accent = t;
            Store.Save(reglages);
            AppliquerTeinte(t, true);
        }

        void AppliquerTeinte(string nom, bool rafraichir)
        {
            string a, b;
            switch (nom)
            {
                case "glacier": a = "#63D2FF"; b = "#4F7DFF"; TeinteGlacier.IsChecked = true; break;
                case "lagon": a = "#7CF29A"; b = "#16B8B0"; TeinteLagon.IsChecked = true; break;
                case "orchidee": a = "#C99BFF"; b = "#FF6FB1"; TeinteOrchidee.IsChecked = true; break;
                default: a = "#FFB02E"; b = "#FF6A3D"; TeinteBraise.IsChecked = true; break;
            }
            Color ca = Color.Parse(a), cb = Color.Parse(b);
            Palette.AccentA = ca; Palette.AccentB = cb;
            Palette.Accent = new SolidColorBrush(ca);
            Palette.AccentFond = new SolidColorBrush(Color.FromArgb(0x26, ca.R, ca.G, ca.B));
            var res = Application.Current.Resources;
            res["AccentBrush"] = Palette.Accent;
            res["AccentFond"] = Palette.AccentFond;
            res["AccentGradient"] = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(ca, 0), new GradientStop(cb, 1) }
            };
            var milieu = Color.FromArgb(0x2E, (byte)((ca.R + cb.R) / 2), (byte)((ca.G + cb.G) / 2), (byte)((ca.B + cb.B) / 2));
            res["Halo"] = new RadialGradientBrush
            {
                Center = new RelativePoint(0.78, -0.10, RelativeUnit.Relative), GradientOrigin = new RelativePoint(0.78, -0.10, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.62, RelativeUnit.Relative), RadiusY = new RelativeScalar(0.80, RelativeUnit.Relative),
                GradientStops = { new GradientStop(milieu, 0), new GradientStop(Color.FromArgb(0, milieu.R, milieu.G, milieu.B), 1) }
            };
            foreach (var k in new[] { "SystemAccentColor", "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3", "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3" }) res[k] = ca;
            if (!rafraichir) return;
            foreach (var i in master) i.RefreshColors();
            Jauge.InvalidateVisual();
            ToutRafraichir();
        }

        // ═════════════ Démonstration : données fictives, rien n'est installé ═════════════

        async Task DemoAsync(string variante)
        {
            bool fige = Program.CaptureDir != null;
            pc = new PcInfo { Model = "PC de démonstration", Windows = "Windows 11 25H2", Cpu = "AMD Ryzen 5 5600X 6-Core Processor", Gpu = "NVIDIA GeForce RTX 3060", Build = 26200 };
            AfficherPc();
            if (!fige) await Task.Delay(900);
            Func<string, string, string, string, string, DriverItem> c = (nom, four, cls, ver, date) =>
                new DriverItem { Name = nom, Provider = four, DeviceClass = cls, Category = Engine.Category(cls), CurrentVersion = ver, CurrentDate = date, InfName = "oem" + (nom.Length % 40 + 3) + ".inf" };
            var l = new List<DriverItem>
            {
                c("NVIDIA GeForce RTX 3060", "NVIDIA", "DISPLAY", "560.94", "13 août 2024"),
                c("Realtek High Definition Audio", "Realtek Semiconductor Corp.", "MEDIA", "6.0.9235.1", "7 sept. 2021"),
                c("Intel(R) Wi-Fi 6 AX200 160MHz", "Intel", "NET", "22.250.1.2", "20 juin 2023"),
                c("Realtek PCIe 2.5GbE Family Controller", "Realtek", "NET", "10.68.815.2023", "15 août 2023"),
                c("AMD SMBus", "Advanced Micro Devices, Inc", "SYSTEM", "5.12.0.38", "30 mars 2020"),
                c("AMD GPIO Controller", "Advanced Micro Devices, Inc", "SYSTEM", "2.2.0.130", "11 mars 2020"),
                c("AMD PSP 11.0 Device", "Advanced Micro Devices Inc.", "SECURITYDEVICES", "5.31.0.0", "9 janv. 2024"),
                c("Intel(R) Wireless Bluetooth(R)", "Intel Corporation", "BLUETOOTH", "23.60.0.1", "2 mai 2024"),
                c("AMD USB 3.10 eXtensible Host Controller", "Advanced Micro Devices, Inc", "USB", "1.0.0.52", "12 juil. 2022"),
                c("Samsung NVMe Controller", "Samsung Electronics Co., Ltd", "SCSIADAPTER", "3.3.0.2003", "21 janv. 2020"),
                c("Logitech G502 HERO Gaming Mouse", "Logitech", "HIDCLASS", "1.3.42.0", "4 oct. 2023"),
                c("Contrôleur Xbox One pour Windows", "Microsoft", "XNACOMPOSITE", "10.0.26100.1", "21 juin 2006"),
                c("Périphérique PCI inconnu", "", "", "Aucun pilote", ""),
                c("NVIDIA High Definition Audio", "NVIDIA Corporation", "MEDIA", "1.4.0.1", "16 févr. 2024"),
                c("AMD Ryzen 5 5600X 6-Core Processor", "Advanced Micro Devices", "PROCESSOR", "10.0.26100.1", "21 avr. 2009"),
                c("MSI G27CQ4 (écran)", "Micro-Star", "MONITOR", "1.0.0.0", "3 mars 2021"),
                c("Generic PnP Monitor", "Microsoft", "MONITOR", "10.0.26100.1", "21 juin 2006"),
            };
            foreach (var i in l) i.HardwareIds.Add(@"PCI\VEN_10DE&DEV_2503&SUBSYS_39761462");
            l[16].IsGeneric = true;
            master = l;
            Publier();
            if (variante.Contains("analyse")) { etapeAnalyse = "Recherche des pilotes dans le catalogue de Microsoft, ça peut prendre une minute…"; Etat(etapeAnalyse); MajAccueil(); return; }
            if (!fige) { Etape("Recherche des pilotes dans le catalogue de Microsoft, ça peut prendre une minute…"); await Task.Delay(1600); }

            if (!variante.Contains("ok"))
            {
                Action<int, string, string, string, string> maj = (i, ver, date, src, taille) =>
                {
                    l[i].NewVersion = ver; l[i].NewDate = date; l[i].Source = src; l[i].SizeText = taille;
                    l[i].State = DriverState.Update; l[i].StateText = "Mise à jour disponible"; l[i].IsSelected = true;
                    l[i].WuUpdate = new object();
                };
                maj(0, "621.47", "1 déc. 2026", "NVIDIA", "1,04 Go");
                maj(1, "6.0.9712.1", "18 mars 2025", "Microsoft", "68 Mo");
                maj(2, "23.110.0.5", "9 févr. 2026", "Microsoft", "41 Mo");
                maj(4, "5.12.0.44", "22 août 2024", "Microsoft", "1 Mo");
                var chipset = c("AMD Chipset Software (B550)", "AMD", "SYSTEM", "7.06.02.123", "");
                chipset.NewVersion = "8.11.26.148"; chipset.Source = "AMD"; chipset.SizeText = "78 Mo"; chipset.Vendor = "amd-chipset";
                chipset.StateText = "Mise à jour disponible"; chipset.State = DriverState.Update; chipset.IsSelected = true; chipset.WuUpdate = new object();
                l.Add(chipset);
                l[12].DeviceIds.Add(@"PCI\VEN_1022&DEV_1485\3&11583659&0&08"); l[12].ProblemCode = 28; Engine.DescribeProblem(l[12]); l[12].State = DriverState.Problem;
                l[7].DeviceIds.Add(@"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_VID&0002054C\7&2A1"); l[7].Name = "Bluetooth HID Device"; l[7].Provider = "Microsoft"; l[7].DeviceClass = "HIDCLASS"; l[7].Category = "Clavier et souris";
                l[7].ProblemCode = 10; Engine.DescribeProblem(l[7]); l[7].State = DriverState.Problem;
            }
            else l.RemoveAt(12);
            if (!fige) { Etape("Recherche du dernier pilote graphique sur nvidia.com…"); await Task.Delay(900); }
            if (historique.Count == 0 && (variante.Contains("histo") || !fige))
            {
                historique.Add(new HistoryEntry { When = DateTime.Now.AddDays(-9), Name = "Intel(R) Wireless Bluetooth(R)", From = "23.40.0.2", To = "23.60.0.1", Ok = true });
                historique.Add(new HistoryEntry { When = DateTime.Now.AddDays(-9), Name = "Realtek PCIe 2.5GbE Family Controller", From = "10.63.1014.2022", To = "10.68.815.2023", Ok = true });
                historique.Add(new HistoryEntry { When = DateTime.Now.AddDays(-34), Name = "AMD PSP 11.0 Device", From = "5.22.0.0", To = "5.31.0.0", Ok = true });
            }
            Conclure(new List<string>());

            if (variante.Contains("install"))
            {
                l[4].StateText = "Mis à jour"; l[4].State = DriverState.Done; l[4].IsSelected = false;
                l[1].StateText = "Mis à jour"; l[1].State = DriverState.Done; l[1].IsSelected = false;
                l[0].StateText = "Téléchargement…"; l[0].State = DriverState.Working; l[0].IsBusy = true; l[0].Progress = 62;
                ReconstruireListe();
            }
        }

        async Task<Engine.InstallOutcome> SimulerAsync(DriverItem it, Action<string> etape)
        {
            etape("Téléchargement");
            for (int p = 0; p <= 100; p += 4) { it.Progress = p; await Task.Delay(45); }
            it.Progress = -1;
            etape("Installation");
            await Task.Delay(1100);
            return new Engine.InstallOutcome { Ok = true, Reboot = it.Source == "NVIDIA" };
        }

        // ═════════════ Aperçus (--capture dossier) ═════════════

        async Task Photo(string nom)
        {
            await Task.Delay(450);
            double k = 1;
            var px = new PixelSize((int)(ClientSize.Width * k), (int)(ClientSize.Height * k));
            using (var img = new RenderTargetBitmap(px, new Vector(96 * k, 96 * k)))
            {
                img.Render(this);
                img.Save(Path.Combine(Program.CaptureDir, nom));
            }
        }

        async Task CapturerAsync()
        {
            try
            {
                Directory.CreateDirectory(Program.CaptureDir);
                await AnalyserAsync("histo");
                await Photo("1-accueil.png");
                AfficherPage(NavPilotes);
                await Photo("2-pilotes.png");
                ChoisirFiltre(Filtre.Tous); ReconstruireListe();
                await Photo("3-pilotes-tous.png");
                await AnalyserAsync("histo install");
                Avancement.IsVisible = true; Avancement.Value = 62; BandeauRedemarrage.IsVisible = true;
                Etat("3 sur 4 : NVIDIA GeForce RTX 3060, téléchargement");
                AfficherPage(NavPilotes);
                await Photo("4-installation.png");
                BandeauRedemarrage.IsVisible = false; Avancement.IsVisible = false;
                await RafraichirSauvegardesAsync(); AfficherPage(NavSauvegardes);
                await Photo("5-sauvegardes.png");
                AfficherPage(NavOutils);
                await Photo("6-outils.png");
                AfficherPage(NavReglages);
                await Photo("7-reglages.png");
                await AnalyserAsync("histo ok");
                AfficherPage(NavAccueil);
                await Photo("8-a-jour.png");
                await AnalyserAsync("histo analyse");
                analyse = true; MajAccueil();
                await Photo("9-analyse.png");
                analyse = false;
                await AnalyserAsync("histo");
                var t = Demander("Mettre à jour 4 pilotes ?", "•  NVIDIA GeForce RTX 3060  (621.47)\n•  Realtek High Definition Audio  (6.0.9712.1)\n•  Intel(R) Wi-Fi 6 AX200 160MHz  (23.110.0.5)\n•  AMD SMBus  (5.12.0.44)\n\nUn point de restauration est créé avant. L'écran peut clignoter pendant l'installation du pilote graphique. Ne ferme pas Pilotis pendant l'installation.", "Mettre à jour");
                await Photo("10-dialogue.png");
                FermerDialogue(false);
                AppliquerTeinte("glacier", true);
                await Photo("11-glacier.png");
                AppliquerTeinte("braise", true);

                // Parcours complet en démonstration : ignorer, installer, nettoyer
                BasculerIgnorer(master[2]);
                var inst = InstallerAsync();
                await Task.Delay(300); FermerDialogue(true);
                await inst;
                await Photo("12-apres-installation.png");
                AfficherPage(NavAccueil);
                await Photo("13-accueil-apres.png");
                Nettoyer_Click(null, null);
                await Task.Delay(1500);
                AfficherPage(NavOutils);
                await Photo("14-nettoyage.png");
                FermerDialogue(true);
                await Task.Delay(1800);
                ChoisirFiltre(Filtre.Ignores); ReconstruireListe(); AfficherPage(NavPilotes);
                await Photo("15-ignores.png");
            }
            catch (Exception ex) { File.WriteAllText(Path.Combine(Program.CaptureDir, "erreur.txt"), ex.ToString()); }
            Close();
        }
    }
}
