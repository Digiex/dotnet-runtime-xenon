// Silverdash360's TileGrid (Silverdash360/src/Silverdash360/Controls/TileGrid.cs) ported to Avalonia, with the parts of
// Motion and UiIdle it uses. Line for line where Silverlight and Avalonia agree; where they differ:
// - Input comes from GamePad.cs's routed events, taken with AddHandler, in place of the Xbox runtime's Control events.
// - The scroll is an Avalonia Animation of the surface's TranslateTransform, cancelled by the next, in place of one
//   Storyboard begun again.
// - The viewport Canvas is as big as the grid (Bounds), and the surface on it as big as its tiles. A Canvas lays its
//   children out at their Left and Top, so the surface stays at 0,0 however wide it is.
// - A scroll starts from where the surface is now, mid-scroll or not, rather than from the last scroll's target.
// - Focus is Avalonia's: Focusable, and IsFocused's changes.
// - UiIdle runs on a DispatcherTimer each 16 ms at Background priority, in place of CompositionTarget.Rendering.
// - Tiles are kept as bitmaps while the grid scrolls, as in Silverdash, unless Motion.CacheWhileScrolling is turned
//   off. On the GPU too the shelf draws faster from bitmaps (CONSOLE.md, "Bitmaps on the GPU").
// The debug server's counters (TilesMade, CachedTiles and the rest) are kept.
using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Silverdash.Controls
{
    // Silverlight's ExponentialEase: EaseIn is (e^(kt) - 1) / (e^k - 1), EaseOut its mirror. Avalonia's own
    // ExponentialEaseOut is 1 - 2^(-10t), a different curve.
    public sealed class ExponentialEaseOut : Easing
    {
        readonly double k, scale;
        public ExponentialEaseOut(double exponent = 5)
        {
            k = exponent;
            scale = Math.Exp(k) - 1;
        }

        public override double Ease(double progress) => 1 - (Math.Exp(k * (1 - progress)) - 1) / scale;
    }

    // How the dashboard moves (Silverdash's Motion): the grid's part of it.
    public static class Motion
    {
        // A grid's scroll to keep the selection in view.
        public static int ScrollMs = 150;

        // A hub section sliding in, and how far it slides.
        public static int SectionMs = 160;
        public static double SectionDistance = 40;

        // Whether the section fades in as it slides, and how long: drawn as one cached picture while it fades.
        public static bool SectionFade = true;
        public static int SectionFadeMs = 300;

        // A hub section's wallpaper fading into the next one's: 0 swaps at once.
        public static int WallpaperFadeMs = 300;

        // Whether a grid keeps its tiles, and the surface they're on, as bitmaps while it scrolls (Silverdash's
        // tilesCached and CacheGrids, on there).
        public static bool CacheWhileScrolling = true;

        // The easing for things coming to rest: quick at first, then settling.
        public static Easing EaseOut() => new ExponentialEaseOut(5);
    }

    // Work for the UI thread that gives way to the user (Silverdash's UiIdle): it runs between frames, a few
    // milliseconds a frame, once the controller has been left alone a while. UI thread only.
    public static class UiIdle
    {
        public const int QuietMs = 250;
        public const int BackgroundQuietMs = 500;
        const int FrameBudgetMs = 30;

        sealed class Job
        {
            public Func<bool> Step;
            public int QuietMs;
        }

        static readonly List<Job> jobs = new();
        static volatile int lastInput;
        static int frameStart;
        static DispatcherTimer timer;

        public static void Input() => lastInput = Environment.TickCount;

        public static int SinceInput => Environment.TickCount - lastInput;

        public static bool HasTime => Environment.TickCount - frameStart < FrameBudgetMs;

        public static void WaitWhileMoving(int quietMs)
        {
            int since;
            while ((since = SinceInput) < quietMs)
                System.Threading.Thread.Sleep(Math.Max(20, quietMs - since));
        }

        public static void Post(Action action) => Run(() =>
        {
            action();
            return false;
        }, QuietMs);

        // Calls the step once the user has been quiet for the time, and again a frame later for as long as it returns
        // true.
        public static void Run(Func<bool> step, int quietMs)
        {
            jobs.Add(new Job { Step = step, QuietMs = quietMs });
            if (timer == null)
            {
                timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Background, (_, _) => OnFrame());
            }
            timer.Start();
        }

        static void OnFrame()
        {
            frameStart = Environment.TickCount;
            foreach (Job job in jobs.ToArray())
            {
                if (!HasTime)
                    break;
                if (SinceInput < job.QuietMs)
                    continue;
                bool more;
                try
                {
                    more = job.Step();
                }
                catch (Exception error)
                {
                    Console.WriteLine($"Idle work failed: {error}");
                    more = false;
                }
                if (!more)
                    jobs.Remove(job);
            }
            if (jobs.Count == 0)
                timer.Stop();
        }
    }

    // Makes the visuals for a TileGrid's items.
    public interface ITileTemplate
    {
        Control Create(object item);

        // Shows or hides the selection on a tile made by Create.
        void SetSelected(Control tile, bool selected, bool focused);
    }

    public enum ScrollDirection
    {
        // Rows of tiles that scroll sideways, like a cover view.
        Horizontal,
        // Columns of tiles that scroll down, like a list.
        Vertical,
    }

    public enum Edge { Left, Right, Top, Bottom }

    public class EdgeEventArgs : EventArgs
    {
        public EdgeEventArgs(Edge edge, int sincePreviousMove)
        {
            Edge = edge;
            SincePreviousMove = sincePreviousMove;
        }

        public Edge Edge { get; }

        // Milliseconds since the move before this one, in any grid.
        public int SincePreviousMove { get; }

        public bool Handled { get; set; }
    }

    public class ItemEventArgs : EventArgs
    {
        public ItemEventArgs(object item, GamePadButton button)
        {
            Item = item;
            Button = button;
        }

        public object Item { get; }
        public GamePadButton Button { get; }
        public bool Handled { get; set; }
    }

    // A grid of tiles moved through with the D-pad and the left stick. It takes focus as one control and draws the
    // selection itself, and only makes tiles for the part that's on screen, so large libraries stay fast. A opens the
    // selected item (ItemInvoked); other buttons are offered to the page through ItemButton.
    public class TileGrid : UserControl
    {
        const double StickThreshold = 0.55;
        // A trigger pulled past this pages; let go below the release, it stops.
        const double TriggerPull = 0.5;
        const double TriggerRelease = 0.3;
        const int TriggerFirstRepeatMs = 450;
        const int TriggerRepeatMs = 180;

        readonly Canvas viewport = new Canvas();
        readonly Canvas surface = new Canvas();
        readonly TranslateTransform scroll = new TranslateTransform();
        readonly TextBlock emptyText = new TextBlock();
        readonly Dictionary<int, Control> realized = new();

        // Tiles made by every grid, and the time that took.
        public static int TilesMade;
        public static int TileMakingMs;
        // The template the tiles on screen were made with.
        ITileTemplate tilesTemplate;
        // The items' TileKeys, each worked out when first needed.
        string[] keys;
        // While new items are shown, the tiles of the items before by TileKey, for the new items that look the same.
        Dictionary<string, Control> reusable;
        System.Threading.CancellationTokenSource scrolling = new();

        IList<object> items = new List<object>();
        int selectedIndex = -1;
        double offset;
        bool focused;
        bool marginWaiting;
        double padOutside;
        int stickDirection;
        DateTime stickLast;
        int stickRepeats;
        int triggerDirection;
        readonly DispatcherTimer triggerRepeat = new DispatcherTimer();

        // Scrolls begun, for a bench's report.
        public int Scrolls;

        public TileGrid()
        {
            Focusable = true;
            TileWidth = 200;
            TileHeight = 200;
            Spacing = 16;
            Lines = 1;
            Direction = ScrollDirection.Horizontal;
            LeadTiles = 1;
            ShowsSelectionUnfocused = true;

            viewport.Clip = new RectangleGeometry();
            surface.RenderTransform = scroll;
            surface.HorizontalAlignment = HorizontalAlignment.Left;
            surface.VerticalAlignment = VerticalAlignment.Top;
            viewport.Children.Add(surface);
            emptyText.FontSize = 24;
            emptyText.Opacity = 0.7;
            emptyText.Foreground = Brushes.White;
            emptyText.TextWrapping = TextWrapping.Wrap;
            emptyText.IsVisible = false;
            viewport.Children.Add(emptyText);
            Content = viewport;

            SizeChanged += (_, _) =>
            {
                viewport.Width = ActualWidth;
                viewport.Height = ActualHeight;
                UpdateClip();
                emptyText.Width = ActualWidth;
                if (TileWidth <= 0)
                {
                    // Tiles as wide as the grid follow its width.
                    DropTiles();
                }
                // A selection made before the grid had a size is scrolled to now.
                if (selectedIndex >= 0 && selectedIndex < items.Count)
                    ScrollTo(selectedIndex, false);
                Realize();
            };
            AddHandler(GamePad.ButtonDownEvent, OnButtonDown);
            AddHandler(GamePad.ThumbStickMovedEvent, OnThumbStickMoved);
            AddHandler(GamePad.TriggerMovedEvent, OnTriggerMoved);
            triggerRepeat.Tick += (_, _) =>
            {
                triggerRepeat.Interval = TimeSpan.FromMilliseconds(TriggerRepeatMs);
                if (!focused || !Page(triggerDirection))
                    StopTriggerRepeat();
            };
        }

        double ActualWidth => Bounds.Width;
        double ActualHeight => Bounds.Height;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == IsFocusedProperty)
            {
                focused = IsFocused;
                RefreshSelection();
                if (!focused)
                    StopTriggerRepeat();
            }
        }

        // LT pages back and RT forward, as on the console's dashboard, and keep paging while held.
        void OnTriggerMoved(object sender, GamePadTriggerMovedEventArgs e)
        {
            int direction = e.Side == GamePadSide.Left ? -1 : 1;
            if (e.Position >= TriggerPull && triggerDirection != direction)
            {
                triggerDirection = direction;
                e.Handled = Page(direction);
                triggerRepeat.Interval = TimeSpan.FromMilliseconds(TriggerFirstRepeatMs);
                triggerRepeat.Start();
            }
            else if (e.Position < TriggerRelease && triggerDirection == direction)
            {
                StopTriggerRepeat();
            }
        }

        void StopTriggerRepeat()
        {
            triggerDirection = 0;
            triggerRepeat.Stop();
        }

        // About how many tiles a screen of the grid shows.
        public int ItemsOnScreen => LinesOnScreen * Lines;

        // The whole lines of tiles on screen at once; a full screen's before the grid is laid out.
        int LinesOnScreen
        {
            get
            {
                bool horizontal = Direction == ScrollDirection.Horizontal;
                double length = horizontal ? ActualWidth : ActualHeight;
                if (length <= 0)
                    length = horizontal ? 1280 : 720;
                double step = horizontal ? StepX : StepY;
                return Math.Max(1, (int)((length + Spacing) / step));
            }
        }

        // Moves the selection a screen of lines back (-1) or forward (1), staying in its row or column; false when
        // it's at that end already.
        public bool Page(int direction)
        {
            UiIdle.Input();
            if (items.Count == 0 || direction == 0)
                return false;
            int line = selectedIndex / Lines;
            int within = selectedIndex % Lines;
            int target = Math.Max(0, Math.Min(LineCount - 1, line + direction * LinesOnScreen));
            if (target == line)
                return false;
            Select(Math.Min(target * Lines + within, items.Count - 1), true);
            return true;
        }

        // Room around the tiles for a selected tile to grow into.
        public double PadOutside
        {
            get => padOutside;
            set
            {
                padOutside = value;
                UpdateClip();
            }
        }

        void UpdateClip()
        {
            ((RectangleGeometry)viewport.Clip).Rect = new Rect(-padOutside, -padOutside,
                ActualWidth + 2 * padOutside, ActualHeight + 2 * padOutside);
        }

        // Tile width; 0 makes a one-column list as wide as the grid.
        public double TileWidth { get; set; }

        double Width0 => TileWidth > 0 ? TileWidth : Math.Max(1, ActualWidth);
        public double TileHeight { get; set; }
        public double Spacing { get; set; }

        // Rows when scrolling sideways, columns when scrolling down.
        public int Lines { get; set; }

        public ScrollDirection Direction { get; set; }

        // How many tiles to keep visible past the selection when scrolling.
        public int LeadTiles { get; set; }

        // Whether the selection shows, dimmed, while the grid doesn't have focus; on by default.
        public bool ShowsSelectionUnfocused { get; set; }

        public bool HasFocus => focused;

        bool ShowsSelection => focused || ShowsSelectionUnfocused;

        public ITileTemplate TileTemplate { get; set; }

        // What an item's tile shows, as text. When it's set, new items whose tiles would look the same as ones on
        // screen keep those tiles, so a refresh makes only the tiles that changed, and the selection stays on its item.
        public Func<object, string> TileKey { get; set; }

        public string EmptyText
        {
            get => emptyText.Text;
            set => emptyText.Text = value;
        }

        public event EventHandler SelectionChanged;
        public event EventHandler<ItemEventArgs> ItemInvoked;
        // A button other than A or the D-pad, with the selected item.
        public event EventHandler<ItemEventArgs> ItemButton;
        // The D-pad pushed past the edge, for moving to another control.
        public event EventHandler<EdgeEventArgs> EdgeReached;

        public IList<object> Items
        {
            get => items;
            set
            {
                if (tilesTemplate != TileTemplate)
                    keys = null;
                string selectedKey = TileKey != null && SelectedItem != null ? KeyAt(selectedIndex) : null;
                KeepTiles();
                items = value ?? new List<object>();
                keys = null;
                emptyText.IsVisible = items.Count == 0;
                selectedIndex = -1;
                StopScroll();
                int select = selectedKey != null ? IndexOfKey(selectedKey) : -1;
                if (select < 0)
                {
                    select = 0;
                    offset = 0;
                }
                else
                {
                    // Where it was, as far as the new items' length allows.
                    bool horizontal = Direction == ScrollDirection.Horizontal;
                    double view = horizontal ? ActualWidth : ActualHeight;
                    offset = Math.Max(0, Math.Min(offset, Math.Max(0, LineCount * Step - Spacing - view)));
                }
                scroll.X = Direction == ScrollDirection.Horizontal ? -offset : 0;
                scroll.Y = Direction == ScrollDirection.Horizontal ? 0 : -offset;
                if (items.Count > 0)
                    Select(select, false);
                Realize();
                DropReusable();
            }
        }

        string KeyAt(int index)
        {
            if (keys == null || keys.Length != items.Count)
                keys = new string[items.Count];
            return keys[index] ??= TileKey(items[index]);
        }

        int IndexOfKey(string key)
        {
            for (int i = 0; i < items.Count; i++)
                if (KeyAt(i) == key)
                    return i;
            return -1;
        }

        // Keeps the tiles on screen, by the keys of the items they show, for new items that look the same; or drops
        // them all.
        void KeepTiles()
        {
            if (TileKey == null || tilesTemplate != TileTemplate)
            {
                DropTiles();
                return;
            }
            reusable = new Dictionary<string, Control>();
            foreach (KeyValuePair<int, Control> tile in realized)
            {
                string key = tile.Key < items.Count ? KeyAt(tile.Key) : null;
                if (key != null && !reusable.ContainsKey(key))
                    reusable.Add(key, tile.Value);
                else
                    surface.Children.Remove(tile.Value);
            }
            realized.Clear();
        }

        void DropReusable()
        {
            if (reusable == null)
                return;
            foreach (Control tile in reusable.Values)
                surface.Children.Remove(tile);
            reusable = null;
        }

        void DropTiles()
        {
            foreach (Control tile in realized.Values)
                surface.Children.Remove(tile);
            realized.Clear();
        }

        public int SelectedIndex
        {
            get => selectedIndex;
            set => Select(value, false);
        }

        public object SelectedItem => selectedIndex >= 0 && selectedIndex < items.Count ? items[selectedIndex] : null;

        // Selects an item without animating, such as when coming back to a page.
        public void SelectItem(object item)
        {
            int index = items.IndexOf(item);
            if (index >= 0)
                Select(index, false);
        }

        // How far the item's line is from the start of the view, along the scroll.
        public double PlaceOf(int index) => (index / Lines) * Step - offset;

        // Shows other items with one selected, scrolled so its line is the given distance from the start of the view
        // (PlaceOf) as far as the ends allow.
        public void ShowItems(IList<object> value, int select, double place)
        {
            items = value ?? new List<object>();
            keys = null;
            DropTiles();
            emptyText.IsVisible = items.Count == 0;
            selectedIndex = -1;
            StopScroll();
            bool horizontal = Direction == ScrollDirection.Horizontal;
            double view = horizontal ? ActualWidth : ActualHeight;
            double total = LineCount * Step - Spacing;
            select = Math.Max(0, Math.Min(items.Count - 1, select));
            offset = Math.Max(0, Math.Min((select / Lines) * Step - place, Math.Max(0, total - view)));
            scroll.X = horizontal ? -offset : 0;
            scroll.Y = horizontal ? 0 : -offset;
            if (items.Count > 0)
                Select(select, false);
            Realize();
        }

        double Step => Direction == ScrollDirection.Horizontal ? StepX : StepY;
        double StepX => Width0 + Spacing;
        double StepY => TileHeight + Spacing;
        int LineCount => (items.Count + Lines - 1) / Lines;

        Point PositionOf(int index)
        {
            int line = index / Lines;
            int within = index % Lines;
            return Direction == ScrollDirection.Horizontal
                ? new Point(line * StepX, within * StepY)
                : new Point(within * StepX, line * StepY);
        }

        void Select(int index, bool animate)
        {
            if (items.Count == 0)
                return;
            index = Math.Max(0, Math.Min(items.Count - 1, index));
            int previous = selectedIndex;
            selectedIndex = index;
            ScrollTo(index, animate);
            if (previous >= 0 && realized.TryGetValue(previous, out Control tile))
            {
                TileTemplate.SetSelected(tile, false, focused);
                tile.ZIndex = 0;
            }
            if (realized.TryGetValue(index, out tile))
            {
                TileTemplate.SetSelected(tile, ShowsSelection, focused);
                tile.ZIndex = 1;
            }
            if (previous != index)
                SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        void RefreshSelection()
        {
            if (selectedIndex >= 0 && realized.TryGetValue(selectedIndex, out Control tile))
                TileTemplate.SetSelected(tile, ShowsSelection, focused);
        }

        void StopScroll()
        {
            scrolling.Cancel();
            scrolling = new System.Threading.CancellationTokenSource();
        }

        // Keeps LeadTiles tiles visible past the selection where there are any.
        void ScrollTo(int index, bool animate)
        {
            bool horizontal = Direction == ScrollDirection.Horizontal;
            double step = horizontal ? StepX : StepY;
            double size = horizontal ? Width0 : TileHeight;
            double view = horizontal ? ActualWidth : ActualHeight;
            if (view <= 0)
                return;
            double position = (index / Lines) * step;
            double total = LineCount * step - Spacing;
            double lead = LeadTiles * step;
            double target = offset;
            if (position - lead < target)
                target = position - lead;
            else if (position + size + lead > target + view)
                target = position + size + lead - view;
            target = Math.Max(0, Math.Min(target, Math.Max(0, total - view)));
            if (target == offset)
            {
                Realize();
                return;
            }
            // Where the scroll is now, mid-animation or not.
            double from = -(horizontal ? scroll.X : scroll.Y);
            offset = target;
            Realize(Math.Min(from, target), Math.Max(from, target), false);
            StopScroll();
            AvaloniaProperty property = horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty;
            // The end value first: an animation's value goes away when it ends or is cancelled.
            scroll.SetValue(property, -target);
            if (!animate)
                return;
            Scrolls++;
            var step1 = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(Motion.ScrollMs),
                Easing = Motion.EaseOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(property, -from) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(property, -target) } },
                },
            };
            CacheTilesWhileMoving();
            _ = step1.RunAsync(surface, scrolling.Token);
        }

        // While the grid scrolls, each tile, and the surface they're on, can be kept drawn as a bitmap, which the
        // scroll only moves; once the grid is still they're drawn as they are again.
        const int SettleMs = 400;

        bool tilesCached;
        bool settleWaiting;
        int lastScroll;

        void CacheTilesWhileMoving()
        {
            if (!Motion.CacheWhileScrolling)
                return;
            lastScroll = Environment.TickCount;
            if (!tilesCached)
                SetTilesCached(true);
            if (!settleWaiting)
            {
                settleWaiting = true;
                UiIdle.Run(() =>
                {
                    if (Environment.TickCount - lastScroll < SettleMs)
                        return true;
                    settleWaiting = false;
                    SetTilesCached(false);
                    return false;
                }, 0);
            }
        }

        // How the grid is drawn now: tiles kept as bitmaps, the surface, where it's scrolled to.
        public int CachedTiles
        {
            get
            {
                int count = 0;
                foreach (Control tile in realized.Values)
                    if (tile.CacheMode != null)
                        count++;
                return count;
            }
        }

        public int RealizedTiles => realized.Count;
        public bool SurfaceCached => surface.CacheMode != null;
        public Point ScrolledTo => new Point(scroll.X, scroll.Y);

        void SetTilesCached(bool cached)
        {
            tilesCached = cached;
            surface.CacheMode = cached ? new BitmapCache() : null;
            foreach (Control tile in realized.Values)
                tile.CacheMode = cached ? new BitmapCache() : null;
        }

        void Realize() => Realize(offset, offset, true);

        // Makes the tiles between the two scroll offsets and a line around them, and drops the rest. A scroll makes
        // only the tiles it shows: the lines around them wait until the user stops, or are made when the next move
        // shows them.
        void Realize(double fromOffset, double toOffset, bool withMargin)
        {
            if (TileTemplate == null || items.Count == 0)
                return;
            bool horizontal = Direction == ScrollDirection.Horizontal;
            double step = horizontal ? StepX : StepY;
            double view = horizontal ? ActualWidth : ActualHeight;
            if (view <= 0)
                view = horizontal ? 1280 : 720;
            int firstLine = Math.Max(0, (int)Math.Floor((fromOffset - step) / step));
            int lastLine = Math.Min(LineCount - 1, (int)Math.Ceiling((toOffset + view + step) / step));
            int first = firstLine * Lines;
            int last = Math.Min(items.Count - 1, (lastLine + 1) * Lines - 1);
            int makeFirst = first;
            int makeLast = last;
            if (!withMargin)
            {
                makeFirst = Math.Max(0, (int)Math.Floor(fromOffset / step)) * Lines;
                makeLast = Math.Min(items.Count - 1, ((int)Math.Floor((toOffset + view) / step) + 1) * Lines - 1);
                if ((makeFirst > first || makeLast < last) && !marginWaiting)
                {
                    marginWaiting = true;
                    UiIdle.Run(() =>
                    {
                        marginWaiting = false;
                        Realize();
                        return false;
                    }, UiIdle.QuietMs);
                }
            }

            var drop = new List<int>();
            foreach (int index in realized.Keys)
                if (index < first || index > last)
                    drop.Add(index);
            foreach (int index in drop)
            {
                surface.Children.Remove(realized[index]);
                realized.Remove(index);
            }
            for (int index = makeFirst; index <= makeLast; index++)
            {
                if (realized.ContainsKey(index))
                    continue;
                string key = reusable != null ? KeyAt(index) : null;
                if (key == null || !reusable.Remove(key, out Control tile))
                {
                    int making = Environment.TickCount;
                    tile = TileTemplate.Create(items[index]);
                    TilesMade++;
                    TileMakingMs += Environment.TickCount - making;
                    tilesTemplate = TileTemplate;
                    surface.Children.Add(tile);
                }
                tile.Width = Width0;
                tile.Height = TileHeight;
                tile.CacheMode = tilesCached ? new BitmapCache() : null;
                Point at = PositionOf(index);
                Canvas.SetLeft(tile, at.X);
                Canvas.SetTop(tile, at.Y);
                TileTemplate.SetSelected(tile, index == selectedIndex && ShowsSelection, focused);
                tile.ZIndex = index == selectedIndex ? 1 : 0;
                realized.Add(index, tile);
            }
        }

        void OnButtonDown(object sender, GamePadButtonEventArgs e) => e.Handled = Press(e.Button);

        // Does what a press of the button does; false when nothing took it.
        public bool Press(GamePadButton button)
        {
            switch (button)
            {
                case GamePadButton.DPadLeft: return Move(-1, 0);
                case GamePadButton.DPadRight: return Move(1, 0);
                case GamePadButton.DPadUp: return Move(0, -1);
                case GamePadButton.DPadDown: return Move(0, 1);
                case GamePadButton.A:
                    if (SelectedItem != null && ItemInvoked != null)
                    {
                        ItemInvoked(this, new ItemEventArgs(SelectedItem, button));
                        return true;
                    }
                    return false;
                default:
                    if (ItemButton != null)
                    {
                        var args = new ItemEventArgs(SelectedItem, button);
                        ItemButton(this, args);
                        return args.Handled;
                    }
                    return false;
            }
        }

        // One move per push, then repeats that speed up while it's held.
        void OnThumbStickMoved(object sender, GamePadThumbStickMovedEventArgs e)
        {
            if (e.Side != GamePadSide.Left)
                return;
            int direction = 0;
            if (Math.Abs(e.XPosition) >= Math.Abs(e.YPosition))
            {
                if (e.XPosition > StickThreshold) direction = 2;
                else if (e.XPosition < -StickThreshold) direction = 1;
            }
            else
            {
                if (e.YPosition > StickThreshold) direction = 3;
                else if (e.YPosition < -StickThreshold) direction = 4;
            }
            if (direction == 0)
            {
                stickDirection = 0;
                return;
            }
            DateTime now = DateTime.Now;
            if (direction == stickDirection)
            {
                double wait = stickRepeats == 0 ? 400 : Math.Max(70, 160 - stickRepeats * 15);
                if ((now - stickLast).TotalMilliseconds < wait)
                    return;
                stickRepeats++;
            }
            else
            {
                stickRepeats = 0;
            }
            stickDirection = direction;
            stickLast = now;
            switch (direction)
            {
                case 1: e.Handled = Move(-1, 0); break;
                case 2: e.Handled = Move(1, 0); break;
                case 3: e.Handled = Move(0, -1); break;
                case 4: e.Handled = Move(0, 1); break;
            }
        }

        // When the last move was, in any grid, and the time before it.
        static int lastMove;
        static int sincePreviousMove = int.MaxValue;

        // Moves the selection by tiles on screen; false at an edge nobody took.
        public bool Move(int dx, int dy)
        {
            UiIdle.Input();
            int now = Environment.TickCount;
            sincePreviousMove = lastMove == 0 ? int.MaxValue : now - lastMove;
            lastMove = now;
            if (items.Count == 0)
                return RaiseEdge(dx < 0 ? Edge.Left : dx > 0 ? Edge.Right : dy < 0 ? Edge.Top : Edge.Bottom);
            // Along the scroll direction a step is a whole line of tiles.
            bool horizontal = Direction == ScrollDirection.Horizontal;
            int along = horizontal ? dx : dy;
            int across = horizontal ? dy : dx;
            int line = selectedIndex / Lines;
            int within = selectedIndex % Lines;
            if (along != 0)
            {
                int target = (line + along) * Lines + within;
                if (line + along < 0 || line + along >= LineCount)
                    return RaiseEdge(horizontal ? (along < 0 ? Edge.Left : Edge.Right) : (along < 0 ? Edge.Top : Edge.Bottom));
                Select(Math.Min(target, items.Count - 1), true);
                return true;
            }
            int next = within + across;
            if (next < 0 || next >= Lines || line * Lines + next >= items.Count)
                return RaiseEdge(horizontal ? (across < 0 ? Edge.Top : Edge.Bottom) : (across < 0 ? Edge.Left : Edge.Right));
            Select(line * Lines + next, true);
            return true;
        }

        bool RaiseEdge(Edge edge)
        {
            if (EdgeReached == null)
                return false;
            var args = new EdgeEventArgs(edge, sincePreviousMove);
            EdgeReached(this, args);
            return args.Handled;
        }
    }
}
