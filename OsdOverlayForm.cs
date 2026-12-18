using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace Win10MediaOsd;

/// <summary>
/// Classic Windows 10-style top-left Media + Volume OSD overlay.
/// Pure GDI+ UpdateLayeredWindow rendering with cached resources, zero focus-stealing,
/// offscreen buffer release on hide, and 0% idle CPU.
/// </summary>
internal sealed class OsdOverlayForm : Form
{
    private enum OsdState
    {
        Hidden,
        FadingIn,
        Visible,
        FadingOut
    }

    private enum HitTarget
    {
        None,
        VolumeTrack,
        MuteButton,
        PrevButton,
        PlayPauseButton,
        NextButton
    }

    private const int FadeInMs = 110;
    private const int FadeOutMs = 200;
    private const int AutoHideMs = 2600;
    private const int AutoHideLongTitleMs = 3500;
    private const int MarqueePauseStartMs = 900;
    private const int MarqueePauseEndMs = 1100;
    private const float MarqueeSpeedLogicalPxPerSec = 48f;
    private const int ShadowPad = 10;

    private readonly AudioVolumeService _audioService;
    private readonly MediaSessionService _mediaService;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly System.Windows.Forms.Timer _hideTimer;

    private int _volumePercent;
    private bool _isMuted;
    private MediaInfo _mediaInfo = MediaInfo.Empty;
    private Bitmap? _albumArt;
    private string _lastTitle = string.Empty;
    private int _titleScrollMax;
    private int _marqueeOffsetPx;
    private long _marqueeStartTicks;

    private OsdState _state = OsdState.Hidden;
    private byte _currentAlpha;
    private long _animStartTicks;
    private byte _animStartAlpha;

    private bool _isMouseInside;
    private bool _isDraggingVolume;
    private HitTarget _hoveredTarget = HitTarget.None;

    private Bitmap? _cachedBitmap;
    private IntPtr _cachedHBitmap;
    private bool _bitmapDirty = true;
    private Size _logicalSize;

    private RenderResources? _res;

    // Hit-test rectangles in client coordinates (pixels)
    private Rectangle _volumeTrackHitRect;
    private Rectangle _volumeBarRect;
    private Rectangle _muteBtnRect;
    private Rectangle _prevBtnRect;
    private Rectangle _playBtnRect;
    private Rectangle _nextBtnRect;

    public event Action<int>? MediaKeyReceived;

    public OsdOverlayForm(AudioVolumeService audioService, MediaSessionService mediaService)
    {
        _audioService = audioService;
        _mediaService = mediaService;
        _volumePercent = audioService.VolumePercent;
        _isMuted = audioService.IsMuted;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = false;
        SetStyle(ControlStyles.Selectable, false);

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        _hideTimer = new System.Windows.Forms.Timer { Interval = AutoHideMs };
        _hideTimer.Tick += OnHideTick;

        // Force handle creation while remaining hidden so PostMessage can target Handle immediately.
        _ = Handle;
        NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |=
                NativeMethods.WS_EX_LAYERED |
                NativeMethods.WS_EX_TOPMOST |
                NativeMethods.WS_EX_TOOLWINDOW |
                NativeMethods.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_APP_MEDIAKEY)
        {
            int vkCode = m.WParam.ToInt32();
            MediaKeyReceived?.Invoke(vkCode);
            TriggerShow();
            m.Result = IntPtr.Zero;
            return;
        }

        if (m.Msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)NativeMethods.MA_NOACTIVATE;
            return;
        }

        if (m.Msg == NativeMethods.WM_NCHITTEST)
        {
            m.Result = (IntPtr)NativeMethods.HTCLIENT;
            return;
        }

        base.WndProc(ref m);
    }

    public void UpdateVolume(int percent, bool isMuted, bool showOsd)
    {
        if (IsDisposed) return;

        bool changed = _volumePercent != percent || _isMuted != isMuted;
        _volumePercent = percent;
        _isMuted = isMuted;

        if (changed)
        {
            _bitmapDirty = true;
        }

        if (showOsd || _state != OsdState.Hidden)
        {
            ShowOrRefresh();
        }
    }

    public void UpdateMedia(MediaInfo info, bool showOsd)
    {
        if (IsDisposed)
        {
            if (info.ThumbnailUpdated)
            {
                info.Thumbnail?.Dispose();
            }
            return;
        }

        if (!info.HasSession)
        {
            _albumArt?.Dispose();
            _albumArt = null;
        }
        else if (info.ThumbnailUpdated)
        {
            if (!ReferenceEquals(_albumArt, info.Thumbnail))
            {
                _albumArt?.Dispose();
                _albumArt = info.Thumbnail;
            }
        }

        if (!string.Equals(info.Title, _lastTitle, StringComparison.Ordinal))
        {
            _lastTitle = info.Title;
            _marqueeOffsetPx = 0;
            _titleScrollMax = 0;
            _marqueeStartTicks = Environment.TickCount64;
        }

        _mediaInfo = info;
        _bitmapDirty = true;

        if (showOsd || _state != OsdState.Hidden)
        {
            ShowOrRefresh();
        }
    }

    public void TriggerShow()
    {
        if (IsDisposed) return;
        ShowOrRefresh();
    }

    private void ShowOrRefresh()
    {
        if (_state == OsdState.Hidden)
        {
            _marqueeOffsetPx = 0;
            _marqueeStartTicks = Environment.TickCount64;
        }

        bool wasDirty = _bitmapDirty || _cachedBitmap is null || _cachedHBitmap == IntPtr.Zero;
        EnsureBitmap();

        if (_state == OsdState.Hidden)
        {
            _currentAlpha = 0;
            PushLayeredFrame(_currentAlpha, showWindow: true);
            StartFade(OsdState.FadingIn);
        }
        else if (_state == OsdState.FadingOut)
        {
            PushLayeredFrame(_currentAlpha, showWindow: false);
            StartFade(OsdState.FadingIn);
        }
        else
        {
            if (wasDirty || _state == OsdState.FadingIn)
            {
                PushLayeredFrame(_currentAlpha, showWindow: false);
            }

            if (_state == OsdState.Visible && _titleScrollMax > 0 && !_animTimer.Enabled)
            {
                _marqueeStartTicks = Environment.TickCount64;
                _animTimer.Start();
            }
        }

        ResetAutoHideTimer();
    }

    private void StartFade(OsdState targetState)
    {
        _state = targetState;
        _animStartTicks = Environment.TickCount64;
        _animStartAlpha = _currentAlpha;
        _animTimer.Start();
    }

    private void ResetAutoHideTimer()
    {
        _hideTimer.Stop();
        if (!_isMouseInside && !_isDraggingVolume)
        {
            _hideTimer.Interval = _titleScrollMax > 0 ? AutoHideLongTitleMs : AutoHideMs;
            _hideTimer.Start();
        }
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        long elapsed = now - _animStartTicks;

        if (_state == OsdState.FadingIn)
        {
            float t = Math.Clamp(elapsed / (float)FadeInMs, 0f, 1f);
            float eased = 1f - (1f - t) * (1f - t);
            _currentAlpha = (byte)Math.Round(_animStartAlpha + (255 - _animStartAlpha) * eased);
            PushLayeredFrame(_currentAlpha, showWindow: false);

            if (t >= 1f)
            {
                _currentAlpha = 255;
                _state = OsdState.Visible;
                if (_titleScrollMax > 0)
                {
                    _marqueeStartTicks = now;
                }
                else
                {
                    _animTimer.Stop();
                }
            }
        }
        else if (_state == OsdState.Visible)
        {
            if (_titleScrollMax <= 0)
            {
                _animTimer.Stop();
                return;
            }

            int scrollMs = Math.Max(300, (int)Math.Round(_titleScrollMax / (MarqueeSpeedLogicalPxPerSec * DpiScale) * 1000f));
            int cycleMs = MarqueePauseStartMs + scrollMs + MarqueePauseEndMs;
            int cyclePos = (int)((now - _marqueeStartTicks) % cycleMs);

            int newOffset;
            if (cyclePos < MarqueePauseStartMs)
            {
                newOffset = 0;
            }
            else if (cyclePos < MarqueePauseStartMs + scrollMs)
            {
                float progress = (cyclePos - MarqueePauseStartMs) / (float)scrollMs;
                newOffset = (int)Math.Round(_titleScrollMax * progress);
            }
            else
            {
                newOffset = _titleScrollMax;
            }

            if (newOffset != _marqueeOffsetPx)
            {
                _marqueeOffsetPx = newOffset;
                _bitmapDirty = true;
                EnsureBitmap();
                PushLayeredFrame(_currentAlpha, showWindow: false);
            }
        }
        else if (_state == OsdState.FadingOut)
        {
            float t = Math.Clamp(elapsed / (float)FadeOutMs, 0f, 1f);
            float eased = t * t;
            _currentAlpha = (byte)Math.Round(_animStartAlpha * (1f - eased));
            PushLayeredFrame(_currentAlpha, showWindow: false);

            if (t >= 1f)
            {
                _currentAlpha = 0;
                _state = OsdState.Hidden;
                _animTimer.Stop();
                _hideTimer.Stop();
                _isMouseInside = false;
                _isDraggingVolume = false;
                _hoveredTarget = HitTarget.None;
                _marqueeOffsetPx = 0;
                _titleScrollMax = 0;

                NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
                ReleaseOffscreenSurface();
            }
        }
        else
        {
            _animTimer.Stop();
        }
    }

    private void OnHideTick(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        if (_isMouseInside || _isDraggingVolume) return;

        if (_state is OsdState.Visible or OsdState.FadingIn)
        {
            StartFade(OsdState.FadingOut);
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _isMouseInside = true;
        _hideTimer.Stop();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isMouseInside = false;
        if (_hoveredTarget != HitTarget.None)
        {
            _hoveredTarget = HitTarget.None;
            _bitmapDirty = true;
            if (_state != OsdState.Hidden)
            {
                EnsureBitmap();
                PushLayeredFrame(_currentAlpha, showWindow: false);
            }
        }

        if (!_isDraggingVolume && _state != OsdState.Hidden)
        {
            ResetAutoHideTimer();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_isDraggingVolume)
        {
            ApplyVolumeFromY(e.Y);
            return;
        }

        HitTarget hit = HitTest(e.Location);
        if (hit != _hoveredTarget)
        {
            _hoveredTarget = hit;
            _bitmapDirty = true;
            if (_state != OsdState.Hidden)
            {
                EnsureBitmap();
                PushLayeredFrame(_currentAlpha, showWindow: false);
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        HitTarget hit = HitTest(e.Location);
        switch (hit)
        {
            case HitTarget.VolumeTrack:
                _isDraggingVolume = true;
                Capture = true;
                ApplyVolumeFromY(e.Y);
                break;

            case HitTarget.MuteButton:
                _audioService.ToggleMute();
                break;

            case HitTarget.PrevButton:
                _ = _mediaService.PreviousTrackAsync();
                break;

            case HitTarget.PlayPauseButton:
                _ = _mediaService.TogglePlayPauseAsync();
                break;

            case HitTarget.NextButton:
                _ = _mediaService.NextTrackAsync();
                break;
        }

        ResetAutoHideTimer();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isDraggingVolume)
        {
            _isDraggingVolume = false;
            Capture = false;
            ResetAutoHideTimer();
        }
    }

    private void ApplyVolumeFromY(int y)
    {
        if (_volumeBarRect.Height <= 0) return;
        float ratio = 1f - Math.Clamp((y - _volumeBarRect.Top) / (float)_volumeBarRect.Height, 0f, 1f);
        int newPercent = (int)Math.Round(ratio * 100f);
        if (newPercent != _volumePercent)
        {
            _audioService.SetVolumePercent(newPercent);
        }
    }

    private HitTarget HitTest(Point pt)
    {
        if (_volumeTrackHitRect.Contains(pt)) return HitTarget.VolumeTrack;
        if (_muteBtnRect.Contains(pt)) return HitTarget.MuteButton;
        if (_mediaInfo.HasSession)
        {
            if (_prevBtnRect.Contains(pt)) return HitTarget.PrevButton;
            if (_playBtnRect.Contains(pt)) return HitTarget.PlayPauseButton;
            if (_nextBtnRect.Contains(pt)) return HitTarget.NextButton;
        }
        return HitTarget.None;
    }

    private float DpiScale => DeviceDpi / 96f;

    private int S(float logical) => (int)Math.Round(logical * DpiScale);

    private RenderResources GetRenderResources()
    {
        int dpi = DeviceDpi;
        if (_res is null || _res.Dpi != dpi)
        {
            _res?.Dispose();
            _res = new RenderResources(dpi);
        }
        return _res;
    }

    private void ReleaseOffscreenSurface()
    {
        if (_cachedHBitmap != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_cachedHBitmap);
            _cachedHBitmap = IntPtr.Zero;
        }
        _cachedBitmap?.Dispose();
        _cachedBitmap = null;
        _bitmapDirty = true;
    }

    private void EnsureBitmap()
    {
        if (!_bitmapDirty && _cachedBitmap is not null && _cachedHBitmap != IntPtr.Zero)
        {
            return;
        }

        _bitmapDirty = false;
        RenderResources res = GetRenderResources();

        int shadow = S(ShadowPad);
        int volW = S(70);
        int panelH = S(164);
        int mediaW = _mediaInfo.HasSession ? S(356) : 0;
        int cardW = volW + mediaW;
        int totalW = cardW + shadow * 2;
        int totalH = panelH + shadow * 2;
        _logicalSize = new Size(totalW, totalH);

        var bmp = new Bitmap(totalW, totalH, PixelFormat.Format32bppPArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            var cardRect = new Rectangle(shadow, shadow, cardW, panelH);
            int radius = S(6);

            // Soft outer drop shadow
            for (int i = 4; i >= 1; i--)
            {
                int spread = S(i * 1.4f);
                var shadowRect = new Rectangle(
                    cardRect.X - spread / 2,
                    cardRect.Y + S(1) - spread / 4,
                    cardRect.Width + spread,
                    cardRect.Height + spread);
                using GraphicsPath sp = CreateRoundedRect(shadowRect, radius + spread / 2);
                g.FillPath(res.ShadowBrushes[4 - i], sp);
            }

            // Main dark acrylic-inspired surface
            using (GraphicsPath cardPath = CreateRoundedRect(cardRect, radius))
            {
                g.FillPath(res.CardBgBrush, cardPath);
                g.DrawPath(res.CardBorderPen, cardPath);
            }

            DrawVolumePanel(g, res, new Rectangle(cardRect.X, cardRect.Y, volW, panelH));

            if (_mediaInfo.HasSession)
            {
                int dividerX = cardRect.X + volW;
                g.DrawLine(res.DividerPen, dividerX, cardRect.Y + S(16), dividerX, cardRect.Bottom - S(16));
                DrawMediaPanel(g, res, new Rectangle(dividerX, cardRect.Y, mediaW, panelH));
            }
        }

        ReleaseOffscreenSurface();
        _bitmapDirty = false;
        _cachedBitmap = bmp;
        _cachedHBitmap = bmp.GetHbitmap(Color.FromArgb(0));
    }

    private void DrawVolumePanel(Graphics g, RenderResources res, Rectangle panel)
    {
        var numRect = new Rectangle(panel.X, panel.Y + S(10), panel.Width, S(26));
        g.DrawString(_volumePercent.ToString(), res.VolumeFont, res.WhiteBrush, numRect, res.CenterFormat);

        int barW = S(5);
        int barX = panel.X + (panel.Width - barW) / 2;
        int barTop = panel.Y + S(42);
        int barBottom = panel.Bottom - S(48);
        int barH = Math.Max(10, barBottom - barTop);
        _volumeBarRect = new Rectangle(barX, barTop, barW, barH);
        _volumeTrackHitRect = new Rectangle(panel.X + S(10), barTop - S(6), panel.Width - S(20), barH + S(12));

        using (GraphicsPath trackPath = CreateRoundedRect(_volumeBarRect, barW / 2f))
        {
            g.FillPath(res.TrackBrush, trackPath);
        }

        int fillH = (int)Math.Round(barH * (_volumePercent / 100f));
        if (fillH > 0)
        {
            var fillRect = new Rectangle(barX, barBottom - fillH, barW, fillH);
            using GraphicsPath fillPath = CreateRoundedRect(fillRect, barW / 2f);
            g.FillPath(_isMuted ? res.MutedFillBrush : res.AccentFillBrush, fillPath);
        }

        if (_hoveredTarget == HitTarget.VolumeTrack || _isDraggingVolume)
        {
            int thumbSize = S(12);
            int thumbY = barBottom - fillH - thumbSize / 2;
            thumbY = Math.Clamp(thumbY, barTop - thumbSize / 2, barBottom - thumbSize / 2);
            var thumbRect = new Rectangle(panel.X + (panel.Width - thumbSize) / 2, thumbY, thumbSize, thumbSize);
            g.FillEllipse(Brushes.White, thumbRect);
        }

        int btnSize = S(36);
        _muteBtnRect = new Rectangle(panel.X + (panel.Width - btnSize) / 2, panel.Bottom - S(42), btnSize, btnSize);
        if (_hoveredTarget == HitTarget.MuteButton)
        {
            using GraphicsPath hp = CreateRoundedRect(_muteBtnRect, S(4));
            g.FillPath(res.HoverBrush, hp);
        }

        DrawSpeakerIcon(g, res, _muteBtnRect, _isMuted || _volumePercent == 0);
    }

    private void DrawMediaPanel(Graphics g, RenderResources res, Rectangle panel)
    {
        int pad = S(16);
        int artSize = S(116);
        int artY = panel.Y + (panel.Height - artSize) / 2;
        var artRect = new Rectangle(panel.X + pad, artY, artSize, artSize);

        using (GraphicsPath artPath = CreateRoundedRect(artRect, S(4)))
        {
            GraphicsState clipState = g.Save();
            g.SetClip(artPath);

            if (_albumArt is not null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(_albumArt, artRect);
            }
            else
            {
                g.FillRectangle(res.ArtTileBrush, artRect);
                DrawMusicNoteIcon(g, res, artRect);
            }

            g.Restore(clipState);
            g.DrawPath(res.ArtBorderPen, artPath);
        }

        int textX = artRect.Right + S(16);
        int textW = panel.Right - S(14) - textX;
        var titleRect = new RectangleF(textX, artRect.Top + S(2), textW, S(26));

        float measuredTitleWidth = g.MeasureString(_mediaInfo.Title, res.TitleFont, PointF.Empty, res.NoWrapFormat).Width;
        _titleScrollMax = measuredTitleWidth > textW + 1f
            ? (int)Math.Ceiling(measuredTitleWidth - textW + S(4))
            : 0;

        if (_titleScrollMax > 0)
        {
            int clampedOffset = Math.Clamp(_marqueeOffsetPx, 0, _titleScrollMax);
            GraphicsState titleClip = g.Save();
            g.SetClip(titleRect);
            g.DrawString(_mediaInfo.Title, res.TitleFont, res.WhiteBrush, textX - clampedOffset, titleRect.Y, res.NoWrapFormat);
            g.Restore(titleClip);
        }
        else
        {
            g.DrawString(_mediaInfo.Title, res.TitleFont, res.WhiteBrush, titleRect, res.EllipsisFormat);
        }

        if (!string.IsNullOrEmpty(_mediaInfo.Artist))
        {
            g.DrawString(_mediaInfo.Artist, res.ArtistFont, res.ArtistBrush, new RectangleF(textX, artRect.Top + S(30), textW, S(24)), res.EllipsisFormat);
        }

        if (!string.IsNullOrEmpty(_mediaInfo.AppName))
        {
            g.DrawString(_mediaInfo.AppName, res.AppFont, res.AppBrush, new RectangleF(textX, artRect.Top + S(56), textW, S(18)), res.EllipsisFormat);
        }

        int btnSize = S(38);
        int btnGap = S(10);
        int btnY = artRect.Bottom - btnSize;

        _prevBtnRect = new Rectangle(textX, btnY, btnSize, btnSize);
        _playBtnRect = new Rectangle(textX + btnSize + btnGap, btnY, btnSize, btnSize);
        _nextBtnRect = new Rectangle(textX + (btnSize + btnGap) * 2, btnY, btnSize, btnSize);

        DrawTransportButton(g, res, _prevBtnRect, HitTarget.PrevButton, enabled: _mediaInfo.CanPrevious, DrawPrevIcon);
        DrawTransportButton(g, res, _playBtnRect, HitTarget.PlayPauseButton, enabled: true, (gr, r, b) =>
        {
            if (_mediaInfo.IsPlaying) DrawPauseIcon(gr, r, b);
            else DrawPlayIcon(gr, r, b);
        });
        DrawTransportButton(g, res, _nextBtnRect, HitTarget.NextButton, enabled: _mediaInfo.CanNext, DrawNextIcon);
    }

    private void DrawTransportButton(
        Graphics g,
        RenderResources res,
        Rectangle rect,
        HitTarget target,
        bool enabled,
        Action<Graphics, Rectangle, Brush> drawIcon)
    {
        if (enabled && _hoveredTarget == target)
        {
            using GraphicsPath hp = CreateRoundedRect(rect, S(4));
            g.FillPath(res.HoverBrush, hp);
        }

        drawIcon(g, rect, enabled ? res.WhiteBrush : res.DisabledBrush);
    }

    private static void DrawSpeakerIcon(Graphics g, RenderResources res, Rectangle rect, bool muted)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 24f;

        Brush brush = muted ? res.MutedIconBrush : res.WhiteBrush;
        Pen pen = muted ? res.MutedIconPen : res.WhiteIconPen;

        PointF[] speakerBody =
        [
            new(cx - 7f * u, cy - 2.6f * u),
            new(cx - 3.8f * u, cy - 2.6f * u),
            new(cx + 0.2f * u, cy - 6.0f * u),
            new(cx + 0.2f * u, cy + 6.0f * u),
            new(cx - 3.8f * u, cy + 2.6f * u),
            new(cx - 7f * u, cy + 2.6f * u)
        ];
        g.FillPolygon(brush, speakerBody);

        if (muted)
        {
            g.DrawLine(pen, cx + 2.8f * u, cy - 3.0f * u, cx + 7.5f * u, cy + 3.0f * u);
            g.DrawLine(pen, cx + 7.5f * u, cy - 3.0f * u, cx + 2.8f * u, cy + 3.0f * u);
        }
        else
        {
            g.DrawArc(pen, cx - 1.5f * u, cy - 3.8f * u, 6.2f * u, 7.6f * u, -52, 104);
            g.DrawArc(pen, cx - 2.0f * u, cy - 6.2f * u, 10.0f * u, 12.4f * u, -52, 104);
        }
    }

    private static void DrawPrevIcon(Graphics g, Rectangle rect, Brush brush)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 26f;

        g.FillRectangle(brush, cx - 5.8f * u, cy - 5.0f * u, 1.8f * u, 10.0f * u);
        PointF[] tri =
        [
            new(cx - 3.4f * u, cy),
            new(cx + 5.2f * u, cy - 5.0f * u),
            new(cx + 5.2f * u, cy + 5.0f * u)
        ];
        g.FillPolygon(brush, tri);
    }

    private static void DrawNextIcon(Graphics g, Rectangle rect, Brush brush)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 26f;

        PointF[] tri =
        [
            new(cx + 3.4f * u, cy),
            new(cx - 5.2f * u, cy - 5.0f * u),
            new(cx - 5.2f * u, cy + 5.0f * u)
        ];
        g.FillPolygon(brush, tri);
        g.FillRectangle(brush, cx + 4.0f * u, cy - 5.0f * u, 1.8f * u, 10.0f * u);
    }

    private static void DrawPlayIcon(Graphics g, Rectangle rect, Brush brush)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 26f;

        PointF[] tri =
        [
            new(cx - 3.8f * u, cy - 5.6f * u),
            new(cx + 5.8f * u, cy),
            new(cx - 3.8f * u, cy + 5.6f * u)
        ];
        g.FillPolygon(brush, tri);
    }

    private static void DrawPauseIcon(Graphics g, Rectangle rect, Brush brush)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 26f;

        g.FillRectangle(brush, cx - 4.4f * u, cy - 5.2f * u, 3.0f * u, 10.4f * u);
        g.FillRectangle(brush, cx + 1.4f * u, cy - 5.2f * u, 3.0f * u, 10.4f * u);
    }

    private static void DrawMusicNoteIcon(Graphics g, RenderResources res, Rectangle rect)
    {
        float cx = rect.X + rect.Width / 2f;
        float cy = rect.Y + rect.Height / 2f;
        float u = rect.Width / 48f;

        g.FillEllipse(res.NoteBrush, cx - 9f * u, cy + 4f * u, 7f * u, 5.5f * u);
        g.FillEllipse(res.NoteBrush, cx + 3f * u, cy + 2f * u, 7f * u, 5.5f * u);
        g.DrawLine(res.NotePen, cx - 2.5f * u, cy + 6.5f * u, cx - 2.5f * u, cy - 9f * u);
        g.DrawLine(res.NotePen, cx + 9.5f * u, cy + 4.5f * u, cx + 9.5f * u, cy - 11f * u);
        g.DrawLine(res.NotePen, cx - 3.5f * u, cy - 9f * u, cx + 10.5f * u, cy - 11f * u);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle rect, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }

        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void PushLayeredFrame(byte alpha, bool showWindow)
    {
        if (_cachedHBitmap == IntPtr.Zero || IsDisposed) return;

        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        int shadow = S(ShadowPad);
        int posX = workArea.Left + S(52) - shadow;
        int posY = workArea.Top + S(52) - shadow;

        if (showWindow)
        {
            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_TOPMOST,
                posX,
                posY,
                _logicalSize.Width,
                _logicalSize.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;

        IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
        if (memDc != IntPtr.Zero)
        {
            IntPtr oldBmp = NativeMethods.SelectObject(memDc, _cachedHBitmap);
            try
            {
                var ptDst = new NativeMethods.POINT(posX, posY);
                var size = new NativeMethods.SIZE(_logicalSize.Width, _logicalSize.Height);
                var ptSrc = new NativeMethods.POINT(0, 0);
                var blend = new NativeMethods.BLENDFUNCTION
                {
                    BlendOp = NativeMethods.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = alpha,
                    AlphaFormat = NativeMethods.AC_SRC_ALPHA
                };

                NativeMethods.UpdateLayeredWindow(
                    Handle,
                    screenDc,
                    ref ptDst,
                    ref size,
                    memDc,
                    ref ptSrc,
                    0,
                    ref blend,
                    NativeMethods.ULW_ALPHA);
            }
            finally
            {
                NativeMethods.SelectObject(memDc, oldBmp);
                NativeMethods.DeleteDC(memDc);
            }
        }

        _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
            _hideTimer.Stop();
            _hideTimer.Dispose();

            _albumArt?.Dispose();
            _albumArt = null;
            _mediaInfo = MediaInfo.Empty;

            _res?.Dispose();
            _res = null;
        }

        ReleaseOffscreenSurface();
        base.Dispose(disposing);
    }

    private sealed class RenderResources : IDisposable
    {
        public int Dpi { get; }

        public Font VolumeFont { get; }
        public Font TitleFont { get; }
        public Font ArtistFont { get; }
        public Font AppFont { get; }

        public StringFormat CenterFormat { get; }
        public StringFormat EllipsisFormat { get; }
        public StringFormat NoWrapFormat { get; }

        public SolidBrush[] ShadowBrushes { get; }
        public SolidBrush CardBgBrush { get; }
        public SolidBrush TrackBrush { get; }
        public SolidBrush AccentFillBrush { get; }
        public SolidBrush MutedFillBrush { get; }
        public SolidBrush HoverBrush { get; }
        public SolidBrush ArtTileBrush { get; }
        public SolidBrush WhiteBrush { get; }
        public SolidBrush ArtistBrush { get; }
        public SolidBrush AppBrush { get; }
        public SolidBrush DisabledBrush { get; }
        public SolidBrush MutedIconBrush { get; }
        public SolidBrush NoteBrush { get; }

        public Pen CardBorderPen { get; }
        public Pen DividerPen { get; }
        public Pen ArtBorderPen { get; }
        public Pen WhiteIconPen { get; }
        public Pen MutedIconPen { get; }
        public Pen NotePen { get; }

        public RenderResources(int dpi)
        {
            Dpi = dpi;
            float scale = dpi / 96f;

            VolumeFont = new Font("Segoe UI", 13.5f, FontStyle.Bold, GraphicsUnit.Point);
            TitleFont = new Font("Segoe UI", 12.5f, FontStyle.Bold, GraphicsUnit.Point);
            ArtistFont = new Font("Segoe UI", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
            AppFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);

            CenterFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            EllipsisFormat = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            NoWrapFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
            NoWrapFormat.FormatFlags |= StringFormatFlags.NoWrap;

            ShadowBrushes =
            [
                new SolidBrush(Color.FromArgb(14, 0, 0, 0)),
                new SolidBrush(Color.FromArgb(28, 0, 0, 0)),
                new SolidBrush(Color.FromArgb(42, 0, 0, 0)),
                new SolidBrush(Color.FromArgb(56, 0, 0, 0))
            ];

            CardBgBrush = new SolidBrush(Color.FromArgb(236, 26, 26, 28));
            TrackBrush = new SolidBrush(Color.FromArgb(65, 255, 255, 255));
            AccentFillBrush = new SolidBrush(Color.FromArgb(0, 120, 212));
            MutedFillBrush = new SolidBrush(Color.FromArgb(145, 145, 152));
            HoverBrush = new SolidBrush(Color.FromArgb(40, 255, 255, 255));
            ArtTileBrush = new SolidBrush(Color.FromArgb(255, 42, 42, 46));
            WhiteBrush = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
            ArtistBrush = new SolidBrush(Color.FromArgb(200, 200, 206));
            AppBrush = new SolidBrush(Color.FromArgb(135, 135, 142));
            DisabledBrush = new SolidBrush(Color.FromArgb(95, 255, 255, 255));
            MutedIconBrush = new SolidBrush(Color.FromArgb(170, 170, 176));
            NoteBrush = new SolidBrush(Color.FromArgb(145, 255, 255, 255));

            CardBorderPen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f);
            DividerPen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f);
            ArtBorderPen = new Pen(Color.FromArgb(35, 255, 255, 255), 1f);

            float iconStroke = Math.Max(1.6f, 1.7f * (36f * scale / 24f));
            WhiteIconPen = new Pen(Color.FromArgb(245, 255, 255, 255), iconStroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            MutedIconPen = new Pen(Color.FromArgb(170, 170, 176), iconStroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            NotePen = new Pen(Color.FromArgb(145, 255, 255, 255), Math.Max(2f, 2.5f * (116f * scale / 48f)));
        }

        public void Dispose()
        {
            VolumeFont.Dispose();
            TitleFont.Dispose();
            ArtistFont.Dispose();
            AppFont.Dispose();

            CenterFormat.Dispose();
            EllipsisFormat.Dispose();
            NoWrapFormat.Dispose();

            foreach (SolidBrush b in ShadowBrushes) b.Dispose();
            CardBgBrush.Dispose();
            TrackBrush.Dispose();
            AccentFillBrush.Dispose();
            MutedFillBrush.Dispose();
            HoverBrush.Dispose();
            ArtTileBrush.Dispose();
            WhiteBrush.Dispose();
            ArtistBrush.Dispose();
            AppBrush.Dispose();
            DisabledBrush.Dispose();
            MutedIconBrush.Dispose();
            NoteBrush.Dispose();

            CardBorderPen.Dispose();
            DividerPen.Dispose();
            ArtBorderPen.Dispose();
            WhiteIconPen.Dispose();
            MutedIconPen.Dispose();
            NotePen.Dispose();
        }
    }
}
