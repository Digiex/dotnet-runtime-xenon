// Silverdash360's hub (Silverdash360/src/Silverdash360/Pages/HubPage.xaml and .cs) ported to Avalonia: the part that
// moves. That is the sections' names along the top, one section shown at a time, and LB and RB or a D-pad push past a
// section's edge moving to the next. The new section slides 40 px in from its side in 160 ms, fading in over 300 ms
// (drawn as one cached picture while it fades), and each section's wallpaper fades into the next one's over 300 ms.
// Also FocusHelper, which the hub gives focus with.
//
// Left out: the profile, clock, logo swap, progress bar, legend and the dashboard's services (library, themes,
// updates). A section is any control with a TileGrid to focus (HubSection). A section is built the first time the user
// stops on it (300 ms quiet, Silverdash's BuildQuietMs), shown meanwhile as an empty view, then faded in. Every
// wallpaper is decoded before the hub is shown, where Silverdash decodes them in idle time and waits for one that
// isn't.
//
// Where Silverlight and Avalonia differ:
// - Storyboards are Avalonia Animations, cancelled by the next. An animation's value goes away when it ends, so each
//   property is given its end value first. The wallpaper on top keeps opacity 1 under its fade, so the swap at the
//   fade's end shows nothing new.
// - Input is GamePad.cs's routed events, which bubble from the focused grid up to the hub.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Silverdash.Controls
{
    // Gives a control focus once it can take it: Focus() fails while a control isn't attached or laid out yet, and the
    // controller's input goes to the focused control only. It tries again each frame for up to about a second. The
    // latest request wins.
    public static class FocusHelper
    {
        const int Frames = 60;
        static Control pending;
        static int framesLeft;
        static DispatcherTimer timer;

        public static void Focus(Control control)
        {
            if (control == null)
                return;
            pending = control;
            framesLeft = Frames;
            timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, (_, _) => Try());
            if (!Try())
                timer.Start();
        }

        static bool Try()
        {
            if (pending == null || pending.Focus() || --framesLeft <= 0)
            {
                pending = null;
                timer.Stop();
                return true;
            }
            return false;
        }
    }

    // One of the hub's sections: what Silverdash's IDashboardModule gives the hub.
    public sealed class HubSection
    {
        public string Id;
        public string Header;
        // Makes the section's view and sets Grid, the control in it that takes focus.
        public Func<HubSection, Control> Build;
        public Control View;
        public TileGrid Grid;
    }
}

namespace Silverdash.Pages
{
    using Silverdash.Controls;

    public sealed class Hub : UserControl
    {
        // Silverdash's: a section is built this long after the last move, a wallpaper waits this long, and a push past
        // an edge moves to the next section only as a press of its own this long after the move before it.
        const int BuildQuietMs = 300;
        const int EdgeCooldownMs = 400;

        // Whether the section is kept as a bitmap while it fades in (Silverdash's SectionHost.CacheMode).
        public static bool CacheWhileFading = true;

        readonly IList<HubSection> sections;
        readonly IList<IImage> wallpapers;
        readonly Image wallpaper = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        readonly Image wallpaperFade = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0 };
        readonly Rectangle wallpaperShade = new Rectangle { IsVisible = false };
        readonly StackPanel headersPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(44, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
        readonly List<TextBlock> headers = new();
        readonly ContentControl sectionHost = new ContentControl
        {
            Margin = new Thickness(0, 22, 0, 10),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
        };
        readonly TranslateTransform sectionSlide = new TranslateTransform();
        // Shown while the section waits to be built; it takes focus so that the bumpers still work.
        readonly Border waitingView = new Border { Focusable = true };
        CancellationTokenSource sliding = new(), fading = new();
        // The section shown, kept for the next hub page: pages are made again on each visit, and the sections outlive
        // them (Silverdash's static current).
        static int current;
        int shownWallpaper = -1;
        bool buildWaiting;

        static readonly IBrush Text = Brushes.White;
        static readonly IBrush SubText = new SolidColorBrush(Color.FromRgb(0xB8, 0xC0, 0xCC));
        static readonly IBrush Accent = new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10));

        // For a bench's report: sections shown, slides, sections built, wallpaper fades begun, ended and cut short,
        // and pushes past an edge that moved to another section.
        public int Shows, Slides, Builds, Fades, FadesDone, FadesCut, EdgeMoves, EdgesHeld;
        public int Current => current;

        // Back to the first section, for a new run of the hub.
        public static void Reset() => current = 0;

        public Hub(IList<HubSection> sections, IList<IImage> wallpapers)
        {
            this.sections = sections;
            this.wallpapers = wallpapers;
            wallpaperShade.Fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xB0, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(0x60, 0, 0, 0), 0.35),
                    new GradientStop(Color.FromArgb(0x90, 0, 0, 0), 1),
                },
            };
            sectionHost.RenderTransform = sectionSlide;
            Grid.SetRow(sectionHost, 1);
            var logo = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "silverdash", FontSize = 30, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD2)) },
                    new TextBlock { Text = "360", FontSize = 30, FontWeight = FontWeight.Bold, Foreground = Accent },
                },
            };
            foreach (HubSection section in sections)
            {
                var header = new TextBlock { Text = section.Header, FontSize = 26, Foreground = SubText, Margin = new Thickness(0, 0, 30, 0) };
                headers.Add(header);
                headersPanel.Children.Add(header);
            }
            var legend = new TextBlock { Text = "LB RB  sections     A  open", FontSize = 18, Foreground = SubText, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(legend, 2);
            Content = new Grid
            {
                Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x1E)),
                Children =
                {
                    wallpaper,
                    wallpaperFade,
                    wallpaperShade,
                    new Grid
                    {
                        Margin = new Thickness(64, 36, 64, 28),
                        RowDefinitions = new RowDefinitions("Auto,*,34"),
                        Children =
                        {
                            new Grid { Height = 64, Children = { new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { logo, headersPanel } } } },
                            sectionHost,
                            legend,
                        },
                    },
                },
            };
            AddHandler(GamePad.ButtonDownEvent, (object _, GamePadButtonEventArgs e) => e.Handled = e.Handled || Press(e.Button));
            // The sections outlive the page: their edges are taken while it's shown, and let go of after.
            AttachedToVisualTree += (_, _) =>
            {
                foreach (HubSection section in sections)
                    if (section.Grid != null)
                        section.Grid.EdgeReached += OnSectionEdge;
                Show(current, 0);
            };
            DetachedFromVisualTree += (_, _) =>
            {
                foreach (HubSection section in sections)
                    if (section.Grid != null)
                        section.Grid.EdgeReached -= OnSectionEdge;
                sectionHost.Content = null;
            };
        }

        // LB and RB move to the section before and after, round the ends.
        public bool Press(GamePadButton button)
        {
            if (button == GamePadButton.LeftShoulder)
            {
                Show((current + sections.Count - 1) % sections.Count, -1);
                return true;
            }
            if (button == GamePadButton.RightShoulder)
            {
                Show((current + 1) % sections.Count, 1);
                return true;
            }
            return false;
        }

        // A move at a section's left or right edge goes to the next section only as a press of its own, this long after
        // the move before it: holding the D-pad or the stick to run through a shelf stops at its end.
        void OnSectionEdge(object sender, EdgeEventArgs e)
        {
            if ((e.Edge == Edge.Left || e.Edge == Edge.Right) && e.SincePreviousMove < EdgeCooldownMs)
            {
                EdgesHeld++;
                e.Handled = true;
                return;
            }
            if (e.Edge == Edge.Left && current > 0)
            {
                EdgeMoves++;
                Show(current - 1, -1);
                e.Handled = true;
            }
            else if (e.Edge == Edge.Right && current < sections.Count - 1)
            {
                EdgeMoves++;
                Show(current + 1, 1);
                e.Handled = true;
            }
        }

        // Shows a section, sliding it in from the side it's on.
        public void ShowSection(int index) => Show(index, Math.Sign(index - current));

        void Show(int index, int direction)
        {
            UiIdle.Input();
            Shows++;
            current = Math.Max(0, Math.Min(sections.Count - 1, index));
            HubSection section = sections[current];
            for (int i = 0; i < headers.Count; i++)
            {
                headers[i].Foreground = i == current ? Text : SubText;
                headers[i].FontWeight = i == current ? FontWeight.Bold : FontWeight.Normal;
            }
            bool ready = section.View != null;
            Host(ready ? section.View : waitingView);
            if (direction != 0)
                Slide(direction);
            if (ready)
            {
                FocusHelper.Focus(section.Grid);
            }
            else
            {
                FocusHelper.Focus(waitingView);
                WaitToBuild();
            }
            ShowWallpaper();
        }

        // A section's view moves from the hub page before, if it's still there, to this one.
        void Host(Control view)
        {
            if (view.Parent is ContentControl oldHost && oldHost != sectionHost)
                oldHost.Content = null;
            sectionHost.Content = view;
        }

        // Builds the section on screen once the user stops on it, and fades it in.
        void WaitToBuild()
        {
            if (buildWaiting)
                return;
            buildWaiting = true;
            UiIdle.Run(() =>
            {
                buildWaiting = false;
                if (sectionHost.Content == waitingView)
                {
                    HubSection section = sections[current];
                    section.View = section.Build(section);
                    Builds++;
                    if (section.Grid != null)
                        section.Grid.EdgeReached += OnSectionEdge;
                    Host(section.View);
                    FocusHelper.Focus(section.Grid);
                    Fade();
                }
                return false;
            }, BuildQuietMs);
        }

        // Each section has a wallpaper of its own, as each blade had one in the console's first dashboard
        // (Silverdash's ThemeService.WallpaperSlot).
        static int WallpaperSlot(string id, int section, int count)
        {
            int slot = id switch
            {
                "home" or "me" or "apps" => 0,
                "games" => 1,
                "media" => 2,
                "settings" => 3,
                _ => section,
            };
            return count > 0 ? slot % count : 0;
        }

        void ShowWallpaper()
        {
            if (wallpapers.Count == 0)
            {
                SetWallpaper(null, false);
                shownWallpaper = -1;
                return;
            }
            int index = WallpaperSlot(sections[current].Id, current, wallpapers.Count);
            if (index == shownWallpaper)
                return;
            SetWallpaper(wallpapers[index], shownWallpaper >= 0);
            shownWallpaper = index;
        }

        // Shows a wallpaper, fading it in over the one before when asked. A fade under way ends at once where it was
        // going.
        void SetWallpaper(IImage source, bool fade)
        {
            if (wallpaperFade.Source != null)
            {
                FadesCut++;
                wallpaper.Source = wallpaperFade.Source;
            }
            fading.Cancel();
            fading = new CancellationTokenSource();
            wallpaperFade.Source = null;
            wallpaperFade.Opacity = 0;
            wallpaperShade.IsVisible = source != null;
            if (!fade || source == null || wallpaper.Source == null || Motion.WallpaperFadeMs <= 0)
            {
                wallpaper.Source = source;
                return;
            }
            Fades++;
            wallpaperFade.Source = source;
            wallpaperFade.Opacity = 1;
            CancellationToken token = fading.Token;
            Run(new Animation
            {
                Duration = TimeSpan.FromMilliseconds(Motion.WallpaperFadeMs),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } },
                },
            }, wallpaperFade, token, () =>
            {
                // The fade is over: the new wallpaper goes underneath, which looks the same.
                FadesDone++;
                wallpaper.Source = wallpaperFade.Source;
                wallpaperFade.Source = null;
                wallpaperFade.Opacity = 0;
            });
        }

        // The section fading in, drawn as a cached picture while it does.
        void Fade()
        {
            if (!Motion.SectionFade)
                return;
            sliding.Cancel();
            sliding = new CancellationTokenSource();
            sectionSlide.X = 0;
            FadeIn(sliding.Token);
        }

        void Slide(int direction)
        {
            Slides++;
            sliding.Cancel();
            sliding = new CancellationTokenSource();
            CancellationToken token = sliding.Token;
            sectionSlide.X = 0;
            Run(new Animation
            {
                Duration = TimeSpan.FromMilliseconds(Motion.SectionMs),
                Easing = Motion.EaseOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(TranslateTransform.XProperty, Motion.SectionDistance * direction) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(TranslateTransform.XProperty, 0d) } },
                },
            }, sectionHost, token, null);
            if (Motion.SectionFade)
                FadeIn(token);
        }

        void FadeIn(CancellationToken token)
        {
            sectionHost.Opacity = 1;
            if (CacheWhileFading)
                sectionHost.CacheMode = new BitmapCache();
            Run(new Animation
            {
                Duration = TimeSpan.FromMilliseconds(Motion.SectionFadeMs),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } },
                },
            }, sectionHost, token, () => sectionHost.CacheMode = null);
        }

        // Runs an animation, then done (on the UI thread) unless it was cancelled.
        static async void Run(Animation animation, Animatable target, CancellationToken token, Action done)
        {
            await animation.RunAsync(target, token);
            if (!token.IsCancellationRequested)
                done?.Invoke();
        }
    }
}
