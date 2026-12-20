using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace Brimly.Notch;

/// Draws the notch: the black shape hanging from the top of the screen, what's inside it, the
/// live cards under it and the widgets beside it. The Windows version of NotchView, ExpandedView,
/// LiveStack and the Merge animations, driven by real SwiftUI-style springs (see Spring.cs).
public sealed class NotchView
{
    public readonly Canvas Root = new() { Background = null };
    readonly NotchModel m;
    readonly Border shell = new();
    readonly Grid inner = new();
    readonly RectangleGeometry innerClip = new();
    readonly Grid collapsedHost = new() { VerticalAlignment = VerticalAlignment.Top };
    readonly Grid expandedHost = new() { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center };
    readonly Grid shadow = new() { IsHitTestVisible = false };
    readonly StackPanel liveStack = new() { Spacing = NotchModel.CardGap };
    readonly Border dock = new() { Height = NotchModel.DockHeight, CornerRadius = new CornerRadius(22), Visibility = Visibility.Collapsed };
    string dockSig = "";
    bool dockShown;
    readonly Canvas widgetLayer = new();
    readonly Pet pet;

    // The shape's animated size, corner radius and distance from the top of the screen.
    readonly Spring sw, sh, sr, sDrop;
    public double WindowWidth = 1300;
    double Cx => WindowWidth / 2;

    bool shownOpen;                 // what the view last drew (open or closed)
    string collapsedSig = "";
    CollapsedView? collapsed;
    PageHost? pageHost;
    string liveSig = "";
    readonly List<LiveCard> cards = new();
    bool widgetsShown;
    TopBarRow? bar;

    public NotchView(NotchModel model)
    {
        m = model;
        Root.RequestedTheme = ElementTheme.Dark;
        sw = new Spring(NotchModel.CollapsedW, _ => Place());
        sh = new Spring(NotchModel.BarHeight, _ => Place());
        sr = new Spring(12, _ => Place());
        sDrop = new Spring(Prefs.S.Island ? 6 : 0, _ => Place());

        inner.Clip = innerClip;
        inner.Children.Add(collapsedHost);
        inner.Children.Add(expandedHost);
        shell.Child = inner;

        Root.Children.Add(widgetLayer);
        Root.Children.Add(liveStack);
        Root.Children.Add(dock);
        Root.Children.Add(shadow);
        Root.Children.Add(shell);
        pet = new Pet(m, Root);

        // Right-click the notch: Settings, Save report, Quit (the Mac's context menu).
        var menu = new MenuFlyout();
        void Item(string text, Action a) { var i = new MenuFlyoutItem { Text = text }; i.Click += (_, _) => a(); menu.Items.Add(i); }
        Item("Hide live activity", () => m.DismissCurrent());
        Item("Settings…", () => m.OpenSettings());
        Item("Save report for the tester…", () => Report.SaveToDesktop(showResult: true));
        menu.Items.Add(new MenuFlyoutSeparator());
        Item("Quit Brimly", App.Quit);
        shell.ContextFlyout = menu;

        // handledEventsToo: buttons and scroll areas inside the page would otherwise swallow
        // the wheel and the drag, and swiping never reached the notch.
        shell.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        shell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPress), true);
        shell.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnRelease), true);
        ApplyTheme();
        Rebuild(force: true);
    }

    // MARK: Shape and theme

    public void ApplyTheme()
    {
        var t = Prefs.S.Theme;
        shell.Background = t switch
        {
            NotchTheme.Frosted => Ui.B(Color.FromArgb(214, 22, 22, 26)),
            NotchTheme.Liquid => new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(150, 70, 70, 80), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(120, 20, 20, 26), Offset = 1 },
                },
            },
            _ => Ui.B(C.Black),
        };
        shell.BorderBrush = Ui.B(t == NotchTheme.Solid ? C.Clear : C.W(t == NotchTheme.Liquid ? 0.28 : 0.12));
        shell.BorderThickness = new Thickness(t == NotchTheme.Solid ? 0 : 0.8);
        foreach (var c in cards) c.ApplyTheme();
    }

    /// Where the notch's shape is now (DIPs, window coordinates).
    public Rect ShapeRect => new(Cx - sw.Value / 2, sDrop.Value, Math.Max(0, sw.Value), Math.Max(0, sh.Value));
    public bool Animating => Animator.Busy;

    void Place()
    {
        double w = Math.Max(0, sw.Value), h = Math.Max(1, sh.Value), r = Math.Max(0, sr.Value), top = sDrop.Value;
        bool topBar = Prefs.S.TopBar;
        if (topBar) w = WindowWidth;
        shell.Width = w;
        shell.Height = h;
        Canvas.SetLeft(shell, Cx - w / 2);
        Canvas.SetTop(shell, top);
        r = Math.Min(r, Math.Min(w, h) / 2);
        shell.CornerRadius = Prefs.S.Island ? new CornerRadius(r) : new CornerRadius(0, 0, r, r);
        innerClip.Rect = new Rect(0, 0, w, h);
        collapsedHost.Width = w;
        // Soft shadow under the open notch: a few faint rings (WinUI has no cheap blurred shadow).
        double so = shownOpen ? 1 : 0;
        shadow.Opacity = so * Math.Clamp((h - NotchModel.BarHeight) / 120, 0, 1);
        shadow.Width = w + 36; shadow.Height = h + 30;
        Canvas.SetLeft(shadow, Cx - w / 2 - 18);
        Canvas.SetTop(shadow, top - 6);
        for (int i = 0; i < shadow.Children.Count; i++)
            if (shadow.Children[i] is Border b) b.CornerRadius = new CornerRadius(r + 18 - i * 3);
        Canvas.SetTop(dock, top + h + NotchModel.CardGap);
        Canvas.SetLeft(dock, Cx - dock.Width / 2);
        Canvas.SetTop(liveStack, top + h + (dockShown ? NotchModel.CardGap + NotchModel.DockHeight : 0));
        Canvas.SetLeft(liveStack, Cx - liveStack.Width / 2);
        pet.NotchMoved(ShapeRect);
    }

    void BuildShadow()
    {
        shadow.Children.Clear();
        for (int i = 0; i < 6; i++)
            shadow.Children.Add(new Border { Background = Ui.B(Color.FromArgb(14, 0, 0, 0)), Margin = new Thickness(i * 3, 0, i * 3, i * 3 + 6) });
    }

    // MARK: Redraw

    /// Called after the model changes. Moves the springs to the new targets and swaps what's inside.
    public void Rebuild(bool force = false)
    {
        var p = Prefs.S;
        bool open = m.Expanded && !m.Closing;
        bool topBar = p.TopBar;

        if (topBar && bar == null) { bar = new TopBarRow(m); collapsedHost.Children.Clear(); collapsedSig = ""; }
        if (!topBar && bar != null) { bar = null; collapsedHost.Children.Clear(); collapsedSig = ""; }

        // Targets
        double tw, th, tr;
        var cs = m.CollapsedSize;
        var es = m.ExpandedSize;
        if (topBar)
        {
            tw = WindowWidth;
            th = NotchModel.TopBarHeight + TopBarRow.DrawerHeight(m);
            tr = th > NotchModel.BarHeight + 1 ? 18 : 0;
        }
        else if (open) { tw = es.Width; th = es.Height; tr = p.Island ? 30 : 26; }
        else
        {
            tw = cs.Width; th = cs.Height;
            tr = p.Island ? th / 2 : (th > NotchModel.BarHeight ? 22 : Math.Min(12, NotchModel.BarHeight / 2));
        }
        double drop = p.Island ? 6 : (topBar && p.BarLowered ? NotchModel.TopBarHeight : 0);
        // Opening: a jelly-like bounce, the width leading and the height following a beat later.
        // Closing: quick and smooth with no wobble. Small changes (activities): a gentle pop.
        if (m.Closing) { sw.To(tw, 0.34, 0.94); sh.To(th, 0.3, 0.96); sr.To(tr, 0.32, 1); }
        else if (open) { sw.To(tw, 0.42, 0.68); sh.To(th, 0.48, 0.74); sr.To(tr, 0.4, 0.8); }
        else { sw.To(tw, 0.36, 0.7); sh.To(th, 0.38, 0.78); sr.To(tr, 0.36, 0.8); }
        sDrop.To(drop, 0.4, 0.82);

        Guard("pet", () => pet.Sync());
        Guard("open", () => { if (open != shownOpen || force) SwapOpen(open); });
        if (open) Guard("page", UpdatePage);
        Guard("collapsed", () => UpdateCollapsed(force));
        Guard("dock", UpdateDock);
        Guard("live", UpdateLiveStack);
        Guard("widgets", UpdateWidgets);
        Guard("bar", () => bar?.Update());
        Place();
    }

    /// One part of the redraw failing shouldn't stop the rest (it's logged for the report).
    static void Guard(string part, Action a)
    {
        try { a(); } catch (Exception e) { Log.Error($"Redraw {part}: {e}"); }
    }

    void SwapOpen(bool open)
    {
        shownOpen = open;
        if (open)
        {
            if (shadow.Children.Count == 0) BuildShadow();
            expandedHost.Visibility = Visibility.Visible;
            expandedHost.IsHitTestVisible = true;
            if (pageHost == null)
            {
                pageHost = new PageHost(m);
                expandedHost.Children.Clear();
                expandedHost.Children.Add(pageHost.Root);
            }
            pageHost.Show(m.Page, animate: false);
            var es = m.ExpandedSize;
            expandedHost.Width = Prefs.S.TopBar ? WindowWidth : es.Width;
            expandedHost.Height = Prefs.S.TopBar ? NotchModel.TopBarHeight + TopBarRow.DrawerHeight(m) : es.Height;
            // The inside grows out of the notch: from 88% and a little higher up, fading in just
            // behind the shape so it never looks pasted on top of it.
            expandedHost.Opacity = 0;
            expandedHost.CenterPoint = new Vector3((float)expandedHost.Width / 2, 0, 0);
            expandedHost.Scale = new Vector3(0.88f, 0.88f, 1);
            expandedHost.Translation = new Vector3(0, -12, 0);
            var grow = new Spring(0, v =>
            {
                float s = (float)(0.88 + 0.12 * v);
                expandedHost.Scale = new Vector3(s, s, 1);
                expandedHost.Translation = new Vector3(0, (float)(-12 * (1 - v)), 0);
            });
            grow.To(1, 0.44, 0.76);
            Ui.Tween(0.3, k => expandedHost.Opacity = k, Ui.EaseOutCubic, delay: 0.05);
            collapsedHost.CenterPoint = new Vector3((float)collapsedHost.ActualWidth / 2, 0, 0);
            if (!Prefs.S.TopBar)
                Ui.Tween(0.12, k => { collapsedHost.Opacity = 1 - k; float s = (float)(1 - 0.08 * k); collapsedHost.Scale = new Vector3(s, s, 1); }, Ui.EaseInCubic);
            collapsedHost.IsHitTestVisible = Prefs.S.TopBar;
        }
        else
        {
            expandedHost.IsHitTestVisible = false;
            // The inside tucks back up into the notch as it shrinks.
            double from = expandedHost.Opacity;
            Ui.Tween(0.16, k =>
            {
                expandedHost.Opacity = from * (1 - k);
                float s = (float)(1 - 0.07 * k);
                expandedHost.Scale = new Vector3(s, s, 1);
                expandedHost.Translation = new Vector3(0, (float)(-10 * k), 0);
            }, Ui.EaseInCubic);
            Ui.Delay(0.15, () =>
            {
                if (shownOpen) return;
                pageHost?.Close();
                pageHost = null;
                expandedHost.Children.Clear();
                expandedHost.Visibility = Visibility.Collapsed;
            });
            // The resting content fades back in while the notch shrinks (Merge.duration × 0.4).
            collapsedHost.IsHitTestVisible = true;
            collapsedHost.CenterPoint = new Vector3((float)collapsedHost.ActualWidth / 2, 0, 0);
            Ui.Tween(0.34, k =>
            {
                if (shownOpen) return;
                collapsedHost.Opacity = k;
                float s = (float)(0.92 + 0.08 * k);
                collapsedHost.Scale = new Vector3(s, s, 1);
            }, Ui.EaseOutCubic, delay: Prefs.S.ReduceMotion ? 0 : 0.2);
        }
    }

    void UpdatePage()
    {
        if (pageHost == null) return;
        var es = m.ExpandedSize;
        if (Prefs.S.TopBar)
        {
            expandedHost.Width = WindowWidth;
            expandedHost.Height = NotchModel.TopBarHeight + TopBarRow.DrawerHeight(m);
        }
        else { expandedHost.Width = es.Width; expandedHost.Height = es.Height; }
        pageHost.Show(m.Page, animate: true);
        pageHost.Update();
    }

    void UpdateCollapsed(bool force)
    {
        if (bar != null)
        {
            if (collapsedHost.Children.Count == 0 || collapsedHost.Children[0] != bar.Root)
            {
                collapsedHost.Children.Clear();
                collapsedHost.Children.Add(bar.Root);
            }
            return;
        }
        var sig = CollapsedView.Signature(m);
        if (sig == collapsedSig && !force) { collapsed?.Update(); return; }
        bool sameKind = collapsed != null && collapsedSig.Split('|')[0] == sig.Split('|')[0];
        collapsedSig = sig;
        var old = collapsed;
        collapsed = new CollapsedView(m);
        collapsedHost.Children.Add(collapsed.Root);
        if (old != null)
        {
            var o = old.Root;
            // A new activity: cross-fade with a slight grow (.opacity + .scale(0.95)).
            if (!sameKind)
            {
                collapsed.Root.Opacity = 0;
                Ui.Fade(collapsed.Root, 1, 0.25);
                Ui.Fade(o, 0, 0.12);
                Ui.Delay(0.14, () => { collapsedHost.Children.Remove(o); old.Dispose(); });
            }
            else { collapsedHost.Children.Remove(o); old.Dispose(); }
        }
    }

    // MARK: Live cards under the open notch

    void UpdateLiveStack()
    {
        bool open = m.Expanded && !m.Closing && !Prefs.S.TopBar;
        var items = open ? m.LiveItems : new List<LiveItem>();
        var sig = string.Join(",", items.Select(i => i.Kind + ":" + i.Id));
        double width = m.ExpandedSize.Width;
        liveStack.Width = width;
        if (sig == liveSig) { foreach (var c in cards) c.Update(); return; }
        bool wasEmpty = liveSig == "";
        liveSig = sig;
        if (!open && cards.Count > 0)
        {
            // Closing: every card shrinks into a blob and shoots up into the notch.
            int n = 0;
            foreach (var c in cards.ToList())
            {
                var el = c.Root;
                int index = n++;
                el.CenterPoint = new Vector3((float)width / 2, (float)NotchModel.CardHeight / 2, 0);
                double dy = -(NotchModel.BarHeight / 2 + NotchModel.CardGap + index * (NotchModel.CardHeight + NotchModel.CardGap) + NotchModel.CardHeight / 2);
                var s = new Spring(0, v =>
                {
                    el.Translation = new Vector3(0, (float)(dy * v), 0);
                    float sx = (float)(1 - v * (1 - 70 / width)), sy = (float)(1 - v * (1 - 24 / NotchModel.CardHeight));
                    el.Scale = new Vector3(sx, sy, 1);
                });
                s.To(1, 0.4, 0.8);
                Ui.Fade(el, 0, 0.3);
            }
            Ui.Delay(0.45, () => { if (liveSig == "") { liveStack.Children.Clear(); cards.Clear(); } });
            return;
        }
        // Keep cards that are still there, add new ones dropping out from under the notch.
        var keep = new List<LiveCard>();
        liveStack.Children.Clear();
        int i2 = 0;
        foreach (var it in items)
        {
            var c = cards.FirstOrDefault(x => x.Item == it) ?? new LiveCard(m, it, width);
            c.Update();
            keep.Add(c);
            liveStack.Children.Add(c.Root);
            if (!cards.Contains(c)) c.DropIn(wasEmpty ? i2 : 0);
            i2++;
        }
        foreach (var c in cards.Except(keep)) c.Dispose();
        cards.Clear(); cards.AddRange(keep);
        liveStack.Padding = new Thickness(0, NotchModel.CardGap, 0, 0);
    }

    // MARK: Pinned apps strip under the notch (Windows only)

    void UpdateDock()
    {
        bool want = m.ShowsDock;
        var apps = Services.PinnedApps.All;
        double width = m.ExpandedSize.Width;
        var t = Prefs.S.Theme;
        dock.Background = Ui.B(t == NotchTheme.Solid ? C.Black : Color.FromArgb(214, 22, 22, 26));
        dock.BorderBrush = Ui.B(t == NotchTheme.Solid ? C.Clear : C.W(0.14));
        dock.BorderThickness = new Thickness(t == NotchTheme.Solid ? 0 : 0.8);
        dock.Width = width;
        string sig = want + "|" + string.Join("|", apps);
        if (sig == dockSig) return;
        dockSig = sig;
        if (want)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            int i = 0;
            if (apps.Count == 0)
                row.Children.Add(Ui.PopIn(Ui.Text("No pinned apps yet", 11, FontWeights.Medium, C.W(0.5)), i++, 0.14));
            foreach (var path in apps)
            {
                var icon = new Border { Width = 30, Height = 30, HorizontalAlignment = HorizontalAlignment.Center, Child = P.Center(Ui.Icon(G.Apps, 18, C.W(0.6))) };
                FileIcons.Fill(icon, path, 30);
                var name = Ui.Text(Services.PinnedApps.Name(path), 9, FontWeights.Medium, C.W(0.75));
                name.HorizontalAlignment = HorizontalAlignment.Center; name.TextTrimming = TextTrimming.CharacterEllipsis; name.MaxWidth = 60;
                var cell = new Grid { Width = 64, Height = 54, CornerRadius = new CornerRadius(12) };
                var v = Ui.V(3, icon, name); v.VerticalAlignment = VerticalAlignment.Center;
                cell.Children.Add(v);
                ToolTipService.SetToolTip(cell, "Open " + Services.PinnedApps.Name(path));
                var p = path;
                var tapped = Ui.Tap(cell, () => { m.DockOpen = false; Services.PinnedApps.Launch(p); }, C.Clear, C.W(0.1), 1.08);
                // Hover shows a small ✕ to unpin it.
                var holder = new Grid();
                holder.Children.Add(tapped);
                var x = Ui.SmallIcon(G.Close, () => Services.PinnedApps.Unpin(p), C.W(0.7), 8);
                x.Width = 18; x.Height = 18; x.HorizontalAlignment = HorizontalAlignment.Right; x.VerticalAlignment = VerticalAlignment.Top;
                x.Visibility = Visibility.Collapsed;
                ToolTipService.SetToolTip(x, "Unpin");
                holder.Children.Add(x);
                holder.PointerEntered += (_, _) => x.Visibility = Visibility.Visible;
                holder.PointerExited += (_, _) => x.Visibility = Visibility.Collapsed;
                row.Children.Add(Ui.PopIn(holder, i++, 0.14));
            }
            if (apps.Count < Services.PinnedApps.Slots)
            {
                var plus = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(9), BorderBrush = Ui.B(C.W(0.25)), BorderThickness = new Thickness(1),
                                        Child = P.Center(Ui.Icon(G.Add, 13, C.W(0.6))) };
                var label = Ui.Text("Add app", 9, FontWeights.Medium, C.W(0.5)); label.HorizontalAlignment = HorizontalAlignment.Center;
                plus.HorizontalAlignment = HorizontalAlignment.Center;
                var add = new Grid { Width = 64, Height = 54, CornerRadius = new CornerRadius(12) };
                var av = Ui.V(3, plus, label); av.VerticalAlignment = VerticalAlignment.Center;
                add.Children.Add(av);
                row.Children.Add(Ui.PopIn(Ui.Tap(add, Services.PinnedApps.Choose, C.Clear, C.W(0.1), 1.08), i++, 0.14));
            }
            dock.Child = row;
            if (!dockShown)
            {
                // Drops out from under the notch, like the side widgets fly out sideways.
                dockShown = true;
                dock.Visibility = Visibility.Visible;
                dock.CenterPoint = new Vector3((float)width / 2, 0, 0);
                dock.Opacity = 0;
                var s = new Spring(0, k =>
                {
                    dock.Translation = new Vector3(0, (float)(-26 * (1 - k)), 0);
                    float sc = (float)(0.9 + 0.1 * k); dock.Scale = new Vector3(sc, sc, 1);
                });
                s.To(1, 0.42, 0.7);
                Ui.Tween(0.22, k => dock.Opacity = k, Ui.EaseOutCubic, delay: 0.06);
                Place();
            }
        }
        else if (dockShown)
        {
            // Tucks back up into the notch.
            dockShown = false;
            Ui.Tween(0.18, k =>
            {
                dock.Opacity = 1 - k;
                dock.Translation = new Vector3(0, (float)(-22 * k), 0);
                float sc = (float)(1 - 0.08 * k); dock.Scale = new Vector3(sc, sc, 1);
            }, Ui.EaseInCubic, () => { if (!dockShown) { dock.Visibility = Visibility.Collapsed; dock.Child = null; } });
            Place();
        }
    }

    // MARK: Widgets beside the open notch

    void UpdateWidgets()
    {
        bool want = m.ShowsWidgets && !m.Closing;
        if (want == widgetsShown) { foreach (var w in widgetLayer.Children.OfType<FrameworkElement>()) (w.Tag as Widget)?.Update(); return; }
        widgetsShown = want;
        var es = m.ExpandedSize;
        double side = m.WidgetSide;
        if (want)
        {
            widgetLayer.Children.Clear();
            foreach (var (kind, left) in new[] { (Prefs.S.LeftWidget, true), (Prefs.S.RightWidget, false) })
            {
                if (kind == WidgetKind.None) continue;
                var w = new Widget(m, kind, side);
                var el = w.Root;
                el.Tag = w;
                double x = left ? Cx - es.Width / 2 - NotchModel.WidgetGap - side : Cx + es.Width / 2 + NotchModel.WidgetGap;
                Canvas.SetLeft(el, x);
                Canvas.SetTop(el, NotchModel.BarHeight + NotchModel.WidgetGap + sDrop.Value);
                widgetLayer.Children.Add(el);
                // Flies out sideways from behind the notch (SideFly).
                double travel = (left ? 1 : -1) * (side / 2 + es.Width / 2);
                el.Translation = new Vector3((float)travel, 0, 0);
                el.Opacity = 0;
                Ui.Delay(left ? 0.1 : 0.16, () =>
                {
                    var s = new Spring(1, v => el.Translation = new Vector3((float)(travel * v), 0, 0));
                    s.To(0, 0.42, 0.72);
                    Ui.Fade(el, 1, 0.18);
                });
            }
        }
        else
        {
            // Shrink into blobs and fly back into the notch.
            foreach (var el in widgetLayer.Children.OfType<FrameworkElement>().ToList())
            {
                double x = Canvas.GetLeft(el) + side / 2;
                double dx = (x < Cx ? 1 : -1) * Math.Abs(x - Cx) * 0.8;
                double dy = -(NotchModel.BarHeight + NotchModel.WidgetGap + side / 2 - NotchModel.BarHeight / 2);
                el.CenterPoint = new Vector3((float)side / 2, (float)side / 2, 0);
                var s = new Spring(0, v =>
                {
                    el.Translation = new Vector3((float)(dx * v), (float)(dy * v), 0);
                    float k = (float)(1 - v * 0.8);
                    el.Scale = new Vector3(k, (float)(1 - v * (1 - 26 / side)), 1);
                });
                s.To(1, 0.4, 0.8);
                Ui.Fade(el, 0, 0.3);
            }
            Ui.Delay(0.45, () => { if (!widgetsShown) widgetLayer.Children.Clear(); });
        }
    }

    /// Rectangles that should take the pointer (and keep the notch open), in window DIPs.
    public Rect BigRect()
    {
        var es = m.ExpandedSize;
        double drop = sDrop.Value;
        if (Prefs.S.TopBar)
            return new Rect(0, 0, WindowWidth, drop + NotchModel.TopBarHeight + TopBarRow.DrawerHeight(m) + 10);
        double tall = es.Height + m.LiveStackHeight + drop;
        double wide = es.Width + (m.ShowsWidgets ? 2 * (m.WidgetSide + NotchModel.WidgetGap) : 0);
        var a = new Rect(Cx - es.Width / 2, 0, es.Width, tall);
        var b = new Rect(Cx - wide / 2, 0, wide, es.Height + drop);
        a.Union(b);
        return new Rect(a.X - 12, a.Y, a.Width + 24, a.Height + 12);
    }

    public Rect PillRect()
    {
        var cs = m.CollapsedSize;
        double drop = sDrop.Value;
        return new Rect(Cx - cs.Width / 2, 0, cs.Width, cs.Height + 2 + drop);
    }

    public Rect? PetRect => pet.Bounds;

    // Swiping between the home page's tiles, three ways:
    //  - two-finger swipe left/right on a touchpad (horizontal scroll),
    //  - the mouse wheel (one notch = one page),
    //  - click-and-drag sideways with the mouse, or drag with a finger on a touchscreen.
    double swipe;
    DateTime lastWheel = DateTime.MinValue, lastFlip = DateTime.MinValue;
    Point? pressAt;

    bool CanSwipe => m.Expanded && !m.Closing && m.Page == Page.Home && m.HomePageCount > 1;

    void Flip(int dir)
    {
        if ((DateTime.Now - lastFlip).TotalSeconds < 0.32) return;      // one swipe, one page
        int before = m.HomePage;
        m.NavForward = dir > 0;
        m.SetHomePage(m.HomePage + dir);
        if (m.HomePage != before) lastFlip = DateTime.Now;
    }

    void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (!CanSwipe) return;
            var pt = e.GetCurrentPoint(shell);
            int d = pt.Properties.MouseWheelDelta;
            bool horizontal = pt.Properties.IsHorizontalMouseWheel;
            if ((DateTime.Now - lastWheel).TotalSeconds > 0.3) swipe = 0;
            lastWheel = DateTime.Now;
            // Touchpads send lots of small steps; a mouse wheel sends 120 per notch.
            swipe += horizontal ? d : -d;
            double need = horizontal ? 60 : 100;
            if (swipe >= need) { Flip(1); swipe = 0; }
            else if (swipe <= -need) { Flip(-1); swipe = 0; }
            e.Handled = true;
        }
        catch (Exception x) { Log.Error("Swipe (wheel): " + x); }
    }

    void OnPress(object sender, PointerRoutedEventArgs e)
    {
        pressAt = CanSwipe ? e.GetCurrentPoint(shell).Position : null;
    }

    void OnRelease(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (pressAt is not Point a || !CanSwipe) return;
            var b = e.GetCurrentPoint(shell).Position;
            pressAt = null;
            double dx = b.X - a.X, dy = b.Y - a.Y;
            // Dragging the page left shows the next one, like a phone.
            if (Math.Abs(dx) > 50 && Math.Abs(dx) > Math.Abs(dy) * 1.5) Flip(dx < 0 ? 1 : -1);
        }
        catch (Exception x) { Log.Error("Swipe (drag): " + x); }
    }
}
