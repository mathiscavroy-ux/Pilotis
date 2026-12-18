using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Pilotis
{
    /// <summary>Le cadran du tableau de bord : part de pilotes à jour, et balayage pendant l'analyse.</summary>
    public class Cadran : Control
    {
        const double Debut = 135, Ouverture = 270;
        static readonly Color Piste = Color.Parse("#1C2440"), Graduation = Color.Parse("#2E3960"), GraduationForte = Color.Parse("#56628F");
        static readonly Color Menthe = Color.Parse("#3EE0A1");

        double cible, affiche, phase;
        bool actif, balayage;
        readonly DispatcherTimer horloge;

        public Cadran()
        {
            horloge = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            horloge.Tick += (s, e) =>
            {
                bool encore = false;
                if (balayage) { phase += 0.012; if (phase > 1.35) phase = 0; encore = true; }
                double ecart = cible - affiche;
                if (Math.Abs(ecart) > 0.0015) { affiche += ecart * 0.12; encore = true; } else affiche = cible;
                InvalidateVisual();
                if (!encore) horloge.Stop();
            };
        }

        public void Regler(bool actif, double part, bool balayage, bool immediat = false)
        {
            this.actif = actif; this.balayage = balayage;
            cible = Math.Max(0, Math.Min(1, part));
            if (!actif) { affiche = 0; }
            if (immediat) affiche = cible;
            if (balayage) phase = immediat ? 0.62 : 0;
            if (immediat) horloge.Stop(); else horloge.Start();
            InvalidateVisual();
        }

        Point Pt(Point c, double r, double deg) { return new Point(c.X + r * Math.Cos(deg * Math.PI / 180), c.Y + r * Math.Sin(deg * Math.PI / 180)); }

        void Arc(DrawingContext ctx, Point c, double r, double debut, double balaye, IBrush brosse, double ep, PenLineCap bout = PenLineCap.Round)
        {
            if (balaye < 0.4) return;
            var g = new StreamGeometry();
            using (var o = g.Open())
            {
                o.BeginFigure(Pt(c, r, debut), false);
                o.ArcTo(Pt(c, r, debut + balaye), new Size(r, r), 0, balaye > 180, SweepDirection.Clockwise);
                o.EndFigure(false);
            }
            ctx.DrawGeometry(null, new Pen(brosse, ep, lineCap: bout), g);
        }

        public override void Render(DrawingContext ctx)
        {
            double w = Bounds.Width, h = Bounds.Height;
            double r = Math.Min(w, h * 1.12) / 2 - 26;
            var c = new Point(w / 2, r + 26);
            const double ep = 15;

            // Graduations, comme sur un compte-tours
            for (int i = 0; i <= 45; i++)
            {
                double a = Debut + Ouverture * i / 45.0;
                bool forte = i % 5 == 0;
                var pen = new Pen(new SolidColorBrush(forte ? GraduationForte : Graduation), forte ? 2 : 1.2, lineCap: PenLineCap.Round);
                ctx.DrawLine(pen, Pt(c, r + 14, a), Pt(c, r + (forte ? 22 : 19), a));
            }

            Arc(ctx, c, r, Debut, Ouverture, new SolidColorBrush(Piste), ep);

            var accent = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Palette.AccentA, 0), new GradientStop(Palette.AccentB, 1) }
            };
            var halo = new SolidColorBrush(Palette.AccentA, 0.13);

            if (balayage)
            {
                double tete = Math.Min(1, phase), queue = Math.Max(0, phase - 0.35);
                if (tete > queue)
                {
                    Arc(ctx, c, r, Debut + Ouverture * queue, Ouverture * (tete - queue), halo, ep + 16);
                    Arc(ctx, c, r, Debut + Ouverture * queue, Ouverture * (tete - queue), accent, ep);
                }
                return;
            }
            if (!actif) return;

            double ok = affiche;
            if (ok >= 0.9995)
            {
                Arc(ctx, c, r, Debut, Ouverture, new SolidColorBrush(Menthe, 0.12), ep + 16);
                Arc(ctx, c, r, Debut, Ouverture, new SolidColorBrush(Menthe), ep);
                return;
            }
            const double jeu = 5;
            double a0 = Math.Min(Ouverture * ok, Ouverture - 16); // le reste garde toujours un segment visible
            if (a0 > jeu)
            {
                Arc(ctx, c, r, Debut, a0 - jeu / 2, new SolidColorBrush(Menthe, 0.10), ep + 16);
                Arc(ctx, c, r, Debut + a0 + jeu / 2, Ouverture - a0 - jeu / 2, halo, ep + 16);
                // Deux arcs à bouts ronds, raccordés à plat au milieu
                Arc(ctx, c, r, Debut, a0 - jeu / 2, new SolidColorBrush(Menthe), ep);
                Arc(ctx, c, r, Debut + a0 + jeu / 2, Ouverture - a0 - jeu / 2, accent, ep);
            }
            else
            {
                Arc(ctx, c, r, Debut, Ouverture, halo, ep + 16);
                Arc(ctx, c, r, Debut, Ouverture, accent, ep);
            }
        }
    }
}
