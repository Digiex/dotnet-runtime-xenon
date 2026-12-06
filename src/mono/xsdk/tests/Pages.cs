// Silverdash360's pages and navigation, ported to Avalonia. Silverdash runs in the Xbox runtime's XboxApplicationFrame:
// 16 XboxApplicationPages navigated by URI with query strings, made again on each visit, B going back, and its own page
// transition (Motion.UsePageTransitions) in place of the platform's. Here:
// - PageFrame is the frame: a ContentControl with a back stack of addresses, which makes pages from factories by
//   path ("/Pages/TitlePage.xaml"). Navigate(address) goes to a page afresh; GoBack, or B that no page took, goes back
//   to the one before, made again. The first page stays.
// - XboxPage is a page: OnNavigatedTo with the query string and whether it was a back, OnNavigatedFrom.
// - The page coming in slides 30 px from the side it's coming from and fades up from 0.3, in 150 ms (Silverdash's
//   PageInMs, PageDistance); the page going is taken away at once (PageOutMs 0). Its own transitions' comment: the
//   platform's fade out then in took 600 ms, with input ignored all the while.
// - BackSelection, which selects a list's row again when B comes back to its page, is Silverdash's.
using System;
using System.Collections.Generic;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Silverdash.Controls
{
    // The row a page's list had selected when it was left, selected again when B comes back to it, as the Xbox
    // Dashboard does; a page opened afresh starts at the top. Pages are made again on each visit, so the rows are kept
    // here, by the page's address.
    public static class BackSelection
    {
        static readonly Dictionary<string, int> left = new();
        static readonly List<string> opening = new();

        // Marks a page about to be navigated to as opened afresh.
        public static void Opening(string page) => opening.Add(page);

        // On a page's OnNavigatedTo: the row it had when it was left if B brought it back, else -1.
        public static int Arrived(string page)
        {
            if (!opening.Remove(page) && left.TryGetValue(page, out int row))
                return row;
            left.Remove(page);
            return -1;
        }

        // On a page's OnNavigatedFrom: the row its list has.
        public static void Leaving(string page, TileGrid grid)
        {
            if (page != null && grid.SelectedIndex >= 0)
                left[page] = grid.SelectedIndex;
        }

        // Selects the row to come back to once the list has its items; true once it has (or there's none).
        public static bool Restore(TileGrid grid, ref int row)
        {
            if (row < 0)
                return true;
            if (grid.Items == null || grid.Items.Count == 0)
                return false;
            grid.SelectedIndex = Math.Min(row, grid.Items.Count - 1);
            row = -1;
            return true;
        }
    }
}

namespace Silverdash.Pages
{
    using Silverdash.Controls;

    public sealed class NavigationArgs
    {
        public string Address;
        public IReadOnlyDictionary<string, string> Query;
        // Whether B (or GoBack) brought the page back.
        public bool Back;
    }

    // A page of the frame.
    public class XboxPage : UserControl
    {
        public PageFrame Frame { get; internal set; }
        public string Address { get; internal set; }

        protected internal virtual void OnNavigatedTo(NavigationArgs e) { }
        protected internal virtual void OnNavigatedFrom() { }
    }

    public sealed class PageFrame : ContentControl
    {
        // Silverdash's Motion: a page coming in, and the one before going (0: at once), and how far it slides.
        public static int PageInMs = 150;
        public static double PageDistance = 30;

        readonly Dictionary<string, Func<XboxPage>> factories = new();
        readonly List<string> backStack = new();
        CancellationTokenSource transition = new();
        XboxPage page;

        // For a bench's report: pages made, navigations afresh and back.
        public int PagesMade, Forwards, Backs;

        public PageFrame()
        {
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
            // B goes back. The first page stays.
            AddHandler(GamePad.ButtonDownEvent, (object _, GamePadButtonEventArgs e) =>
            {
                if (e.Button == GamePadButton.B && CanGoBack)
                {
                    GoBack();
                    e.Handled = true;
                }
            });
        }

        public XboxPage Page => page;
        public bool CanGoBack => backStack.Count > 1;

        public void Register(string path, Func<XboxPage> make) => factories[path] = make;

        // Goes to a page afresh: it starts at its top.
        public void Navigate(string address)
        {
            Forwards++;
            BackSelection.Opening(address);
            backStack.Add(address);
            Show(address, false);
        }

        public void GoBack()
        {
            if (!CanGoBack)
                return;
            Backs++;
            backStack.RemoveAt(backStack.Count - 1);
            Show(backStack[^1], true);
        }

        void Show(string address, bool back)
        {
            UiIdle.Input();
            if (page != null)
            {
                page.OnNavigatedFrom();
                page.Frame = null;
            }
            int mark = address.IndexOf('?');
            string path = mark < 0 ? address : address.Substring(0, mark);
            var query = new Dictionary<string, string>();
            if (mark >= 0)
                foreach (string pair in address.Substring(mark + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int equals = pair.IndexOf('=');
                    if (equals < 0)
                        query[Uri.UnescapeDataString(pair)] = "";
                    else
                        query[Uri.UnescapeDataString(pair.Substring(0, equals))] = Uri.UnescapeDataString(pair.Substring(equals + 1));
                }
            page = factories[path]();
            PagesMade++;
            page.Frame = this;
            page.Address = address;
            page.RenderTransform = new TranslateTransform();
            Content = page;
            page.OnNavigatedTo(new NavigationArgs { Address = address, Query = query, Back = back });
            Enter(back ? -1 : 1);
        }

        // The page coming in: slid from the side it's coming from and faded up, as Silverdash's PageTransition.
        void Enter(int direction)
        {
            transition.Cancel();
            transition = new CancellationTokenSource();
            if (PageInMs <= 0)
                return;
            page.Opacity = 1;
            var token = transition.Token;
            _ = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(PageInMs),
                Easing = Motion.EaseOut(),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(TranslateTransform.XProperty, PageDistance * direction) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(TranslateTransform.XProperty, 0d) } },
                },
            }.RunAsync(page, token);
            _ = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(PageInMs),
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.3) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } },
                },
            }.RunAsync(page, token);
        }
    }
}
