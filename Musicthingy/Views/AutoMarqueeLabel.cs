using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Layouts;
using System.Collections.Generic;

namespace Musicthingy.Views;

public class AutoMarqueeLabel : ContentView
{
    private readonly AbsoluteLayout _canvas;
    private readonly Label _label1;
    private readonly Label _label2;

    private double _textWidth;
    private double _cycleWidth;

    private double _lastWidth;
    private double _lastHeight;

    // Width the labels were last framed at. The restart no-op guard keys on
    // THIS (not on _lastWidth, which OnSizeAllocated overwrites before calling
    // Restart) so a real width change always re-frames. Height is deliberately
    // not part of the guard: the label frames are sized from the MEASURED text
    // height, so a height-only change (pane resize animation) is a no-op and
    // must not keep aborting/restarting the marquee.
    private double _appliedWidth = -1;

    // Restart no-op guard + measured text width cache (see Restart()). The
    // cache key MUST carry the font: the pane renders the same track title at
    // 21dp (full player) and 16dp (compact header / carousel clones), so a
    // text-only key returned one font's width for every other font. The stale
    // width clipped the title and gave the marquee a wrong end point (the
    // "title cut off randomly / scrolling stops at the wrong spot" reports).
    private string? _lastRestartText;
    private static readonly Dictionary<(string Text, double FontSize, FontAttributes Attributes), Size> _measuredCache = new();
    private const int MeasuredCacheLimit = 256;

    private const double ScrollSpeed = 35.0;
    private const double GapWidth = 60.0;
    private const uint PauseDurationMs = 3500u;

    // ROUND 11 REVERT of the round-10 rate cut: the user can see the
    // smoother crawl and the marquee was never the bottleneck. Back to the
    // original 16ms cadence exactly as upstream had it.
    private const uint AnimationFrameRateMs = 16u;

    public static readonly BindableProperty TextProperty =
        BindableProperty.Create(nameof(Text), typeof(string), typeof(AutoMarqueeLabel), string.Empty,
            propertyChanged: (b, o, n) => ((AutoMarqueeLabel)b).Restart());

    public static readonly BindableProperty TextColorProperty =
        BindableProperty.Create(nameof(TextColor), typeof(Color), typeof(AutoMarqueeLabel), Colors.White,
            propertyChanged: (b, o, n) => ((AutoMarqueeLabel)b).ApplyStyles());

    public static readonly BindableProperty FontSizeProperty =
        BindableProperty.Create(nameof(FontSize), typeof(double), typeof(AutoMarqueeLabel), 14.0,
            propertyChanged: (b, o, n) => ((AutoMarqueeLabel)b).Restart());

    public static readonly BindableProperty FontAttributesProperty =
        BindableProperty.Create(nameof(FontAttributes), typeof(FontAttributes), typeof(AutoMarqueeLabel), FontAttributes.None,
            propertyChanged: (b, o, n) => ((AutoMarqueeLabel)b).Restart());

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public Color TextColor
    {
        get => (Color)GetValue(TextColorProperty);
        set => SetValue(TextColorProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontAttributes FontAttributes
    {
        get => (FontAttributes)GetValue(FontAttributesProperty);
        set => SetValue(FontAttributesProperty, value);
    }

    public AutoMarqueeLabel()
    {
        _label1 = CreateLabel();
        _label2 = CreateLabel();

        _canvas = new AbsoluteLayout();

        AbsoluteLayout.SetLayoutBounds(_label1, new Rect(0, 0, -1, -1));
        AbsoluteLayout.SetLayoutFlags(_label1, AbsoluteLayoutFlags.None);

        AbsoluteLayout.SetLayoutBounds(_label2, new Rect(0, 0, -1, -1));
        AbsoluteLayout.SetLayoutFlags(_label2, AbsoluteLayoutFlags.None);

        _canvas.Children.Add(_label1);
        _canvas.Children.Add(_label2);

        // Grid's native clipping is heavily optimized compared to calculating custom Geometry clips
        var viewport = new Grid
        {
            IsClippedToBounds = true,
            Children = { _canvas }
        };

        Content = viewport;

        // Use Loaded/Unloaded to save battery when the user navigates away
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // A hidden label (carousel neighbor page, collapsed header) has no
        // business running a 16ms animation, and a shown one must restart:
        // hiding aborted its animation. IsVisible toggles exactly at the swipe
        // boundary, so this is where the marquee's lifetime belongs.
        PropertyChanged += OnSelfPropertyChanged;
    }

    private void OnSelfPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != IsVisibleProperty.PropertyName)
            return;

        if (IsVisible)
        {
            _lastRestartText = null; // the abort below killed the animation
            Restart();
        }
        else
        {
            this.AbortAnimation("Marquee");
        }
    }

    private void OnLoaded(object? sender, EventArgs e)
    {
        // A label that was detached (page tree rebuild, hidden carousel page)
        // had its animation aborted; without dropping the no-op state the
        // restart would be skipped and the title would stay parked at
        // whatever translation it died with.
        _lastRestartText = null;
        _appliedWidth = -1;

        // Hidden at attach time (carousel neighbor page): stay parked until
        // IsVisible restarts it (OnSelfPropertyChanged).
        if (IsVisible)
            Restart();
    }

    private void OnUnloaded(object? sender, EventArgs e) => this.AbortAnimation("Marquee");

    // Replaces SizeChanged event - safer for memory management and avoids delegate allocations
    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);

        if (Math.Abs(_lastWidth - width) < 0.5 && Math.Abs(_lastHeight - height) < 0.5)
            return;

        _lastWidth = width;
        _lastHeight = height;

        // Pass the allocated width explicitly: Width can still hold the
        // PREVIOUS arrangement while this callback runs, and Restart compares
        // the measured text width against it to decide whether the title fits.
        // A stale width made a long title look like it fit (clipped, no
        // marquee) or made a short one scroll forever.
        Restart(width);
    }

    private Label CreateLabel()
    {
        return new Label
        {
            LineBreakMode = LineBreakMode.NoWrap,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Start,
            VerticalTextAlignment = TextAlignment.Center
        };
    }

    private void ApplyStyles()
    {
        _label1.TextColor = TextColor;
        _label1.FontSize = FontSize;
        _label1.FontAttributes = FontAttributes;

        _label2.TextColor = TextColor;
        _label2.FontSize = FontSize;
        _label2.FontAttributes = FontAttributes;
    }

    private void Restart() => Restart(Width);

    private void Restart(double width)
    {
        this.AbortAnimation("Marquee");

        var text = Text ?? string.Empty;

        // ROUND 13: skip the whole restart when neither the text nor the
        // control width changed since the last one. This control lives in
        // clusters (the pane instantiates 4-8 of them: compact header, full
        // header, and BOTH carousel neighbor pages), and each queue change
        // fires Restart on all of them at once; each Restart re-assigns
        // label text (an invalidation even when the string is identical)
        // and runs a fresh Measure. The text-equality check makes the common
        // case - same track, noise-triggered restart - a no-op.
        if (text == _lastRestartText &&
            Math.Abs(_appliedWidth - width) < 0.5 &&
            _label1.TextColor == TextColor &&
            Math.Abs(_label1.FontSize - FontSize) < 0.01 &&
            _label1.FontAttributes == FontAttributes)
        {
            return;
        }
        _lastRestartText = text;
        _appliedWidth = width;

        ApplyStyles();

        _label1.Text = text;
        _label2.Text = text;

        // AbsoluteLayout: -1 means "auto size to content". A zero/NaN frame
        // clips the text before the first layout pass has allocated us.
        if (string.IsNullOrWhiteSpace(text) || width <= 0)
        {
            _label2.IsVisible = false;
            _canvas.TranslationX = 0;
            return;
        }

        // ROUND 13: measured text width cache. Measure(double.Inf, double.Inf)
        // is a full native text-layout pass; with 4-8 labels per pane and a
        // restart on every queue/current-track change that is up to 8 native
        // measures per track switch - and on a debug build the Measure calls
        // themselves are also un-cached. The key is (text, font) which is all
        // the measurement depends on; it survives size changes (unlimited
        // width means the available width never affected it) and is bounded
        // because track titles stream forever.
        Size measured;
        var cacheKey = (text, FontSize, FontAttributes);
        if (_measuredCache.TryGetValue(cacheKey, out Size cached))
        {
            measured = cached;
        }
        else
        {
            measured = _label1.Measure(double.PositiveInfinity, double.PositiveInfinity);

            // Only cache a REAL native measurement: before the handler exists
            // Measure returns a rough fallback, and caching it made that
            // title permanently wrong in every other label instance.
            if (_label1.Handler != null && measured.Width > 0 && measured.Height > 0)
            {
                if (_measuredCache.Count >= MeasuredCacheLimit)
                    _measuredCache.Clear();
                _measuredCache[cacheKey] = measured;
            }
        }
        _textWidth = measured.Width;

        // The row height comes from the MEASURED text, never from this
        // control's allocated Height: AbsoluteLayout treats an explicit child
        // height as final, so a single transiently-large pass (animation,
        // pane transition) would ratchet the label - and with it the header
        // row - to that height for the rest of the process. That is what
        // pushed the title/icon down onto the tags and slider.
        double lineHeight = measured.Height > 0 ? Math.Ceiling(measured.Height) : -1;

        // Text fits, disable marquee completely
        if (_textWidth <= width)
        {
            _label2.IsVisible = false;
            _cycleWidth = 0;
            AbsoluteLayout.SetLayoutBounds(_label1, new Rect(0, 0, _textWidth, lineHeight));
            _canvas.TranslationX = 0;
            return;
        }

        _label2.IsVisible = true;
        _cycleWidth = _textWidth + GapWidth;

        AbsoluteLayout.SetLayoutBounds(_label1, new Rect(0, 0, _textWidth, lineHeight));
        AbsoluteLayout.SetLayoutBounds(_label2, new Rect(_cycleWidth, 0, _textWidth, lineHeight));

        _canvas.TranslationX = 0;

        StartAnimation(width);
    }

    private void StartAnimation(double width)
    {
        double distance1 = _textWidth - width;
        double distance2 = width + GapWidth;

        double duration1 = (distance1 / ScrollSpeed) * 1000.0;
        double duration2 = (distance2 / ScrollSpeed) * 1000.0;

        double totalDuration = duration1 + duration2 + PauseDurationMs * 2;

        double p1 = PauseDurationMs / totalDuration;
        double p2 = (PauseDurationMs + duration1) / totalDuration;
        double p3 = (PauseDurationMs * 2 + duration1) / totalDuration;

        var animation = new Animation();

        animation.Add(0.0, p1, new Animation(v => _canvas.TranslationX = v, 0, 0));
        animation.Add(p1, p2, new Animation(v => _canvas.TranslationX = v, 0, -distance1));
        animation.Add(p2, p3, new Animation(v => _canvas.TranslationX = v, -distance1, -distance1));
        animation.Add(p3, 1.0, new Animation(v => _canvas.TranslationX = v, -distance1, -_cycleWidth));

        animation.Commit(
            owner: this,
            name: "Marquee",
            rate: AnimationFrameRateMs, // Using 8ms for 120Hz support
            length: (uint)totalDuration,
            easing: Easing.Linear,
            repeat: () =>
            {
                _canvas.TranslationX = 0;
                return true;
            });
    }

    // Forgiving right-edge slack for the fitted-text case: the measured text
    // advance and the actual glyph rendering can differ by a pixel or two.
    private const double TextHitTolerance = 8.0;

    /// <summary>
    /// True when <paramref name="point"/> - given in this control's own
    /// coordinate space - lands on the rendered TEXT rather than the empty
    /// rest of the control. Used by the player pane so clicking the title
    /// text acts as "scroll to track" while clicks on the empty strip (or
    /// the artist line below) do nothing. Marquee-aware: while the text is
    /// scrolling, the test follows the two sweeping text copies at their
    /// current canvas offset, so only points actually over text count.
    /// </summary>
    public bool HitTestText(Point point)
    {
        if (double.IsNaN(Width) || Width <= 0 || Height <= 0)
            return false;

        if (point.X < 0 || point.X > Width || point.Y < 0 || point.Y > Height)
            return false;

        var text = Text;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        // Text fits inside the control: only the glyph run counts.
        // Restart() parks the label frame at X=0 in that case.
        if (_textWidth <= Width)
            return point.X <= _textWidth + TextHitTolerance;

        // Marquee active: copy 1 occupies [TranslationX, TranslationX+width]
        // and copy 2 sits one cycle further right; both sweep the strip.
        double t = _canvas.TranslationX;
        double start1 = t;
        double end1 = t + _textWidth;
        double start2 = t + _cycleWidth;
        double end2 = start2 + _textWidth;

        return (point.X >= start1 && point.X <= end1) ||
               (point.X >= start2 && point.X <= end2);
    }
}
