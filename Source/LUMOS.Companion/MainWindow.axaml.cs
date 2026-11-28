using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace LUMOS.Companion;

public sealed partial class MainWindow : Window
{
    private readonly DesktopProtocolClient _client;
    private readonly CompanionAudioPlayer _audioPlayer = new();
    private readonly CompanionVideoEngine _videoEngine;
    private readonly DispatcherTimer _resizeDebounceTimer;
    private WinSuperKeyHook? _superHook;
    private Boolean _audioForwardEnabled;
    private Boolean _syncingAudioUi;
    private Boolean _vectorModeActive;
    private Boolean _requestedFontsThisSession;
    private Int32 _videoRedrawPending;

    private WriteableBitmap? _bitmap;
    private Int32 _bitmapW;
    private Int32 _bitmapH;
    private Int32 _framePending;
    private Boolean _localSuperDown;
    private Int32 _pendingResizeW = 1280;
    private Int32 _pendingResizeH = 720;
    private Int32 _pendingScalePct = 100;
    private Int32 _lastSentMouseX = -1;
    private Int32 _lastSentMouseY = -1;
    private Int64 _lastMouseMoveSendMs;
    private List<CompanionThemeDefinition> _availableThemes = [];
    private CompanionThemeDefinition _activeTheme = CompanionThemeDefinition.Mosaic;

    public MainWindow() : this(null, DesktopProtocolClient.DefaultPort, null)
    {
    }

    public MainWindow(String? initialHost, Int32 port, String? initialTheme = null)
    {
        InitializeComponent();

        _availableThemes = [.. CompanionThemeCatalog.LoadAll()];
        CompanionThemeDefinition resolved = ResolveInitialTheme(initialTheme);
        ApplyCompanionTheme(resolved);

        if (!String.IsNullOrWhiteSpace(initialHost))
        {
            HostInput.Text = initialHost;
        }

        _client = new DesktopProtocolClient(initialHost, port);
        _videoEngine = new CompanionVideoEngine(_client);
        VectorSurface.AttachVideoEngine(_videoEngine);
        _videoEngine.VideoFrameReady += OnVideoFrameReady;

        _client.ConnectionChanged += OnConnectionChanged;
        _client.FrameUpdated += OnFrameUpdated;
        _client.DisplayListReceived += OnDisplayListReceived;
        _client.FontAssetReceived += OnFontAssetReceived;
        _client.ImageAssetReceived += OnImageAssetReceived;
        _client.StatusUpdated += OnStatusUpdated;
        _client.ClipboardReceived += OnClipboardReceived;
        _client.AccessibilityAnnouncement += OnAccessibilityAnnouncement;
        _client.AudioPcmReceived += OnAudioPcmReceived;
        _client.RemoteAudioStateReceived += OnRemoteAudioStateReceived;

        _audioForwardEnabled = LoadAudioForwardSetting();
        _syncingAudioUi = true;
        AudioForwardCheckBox.IsChecked = _audioForwardEnabled;
        _syncingAudioUi = false;
        UpdateAudioUi();
        _client.SendAudioControl(_audioForwardEnabled, _audioForwardEnabled);

        _resizeDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _resizeDebounceTimer.Tick += OnResizeDebounceTick;

        DisplaySurface.PointerMoved += OnSurfacePointerMoved;
        DisplaySurface.PointerPressed += OnSurfacePointerPressed;
        DisplaySurface.PointerReleased += OnSurfacePointerReleased;
        DisplaySurface.PointerWheelChanged += OnSurfacePointerWheelChanged;
        DisplaySurface.TextInput += OnSurfaceTextInput;

        // Tunnel key handler so Tab / Shift+Tab and Ctrl+C/X/V are captured before Avalonia focus navigation
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
        PropertyChanged += OnWindowPropertyChanged;
    }

    private void OnWindowOpened(Object? sender, EventArgs e)
    {
        if (!String.IsNullOrWhiteSpace(Program.SnapshotUiPath))
        {
            Width = 960;
            Height = 580;
            Dispatcher.UIThread.Post(async () =>
            {
                await Task.Delay(180);
                try
                {
                    Int32 rw = Math.Max(320, (Int32)Math.Round(ClientSize.Width > 100 ? ClientSize.Width : 960));
                    Int32 rh = Math.Max(200, (Int32)Math.Round(ClientSize.Height > 100 ? ClientSize.Height : 580));
                    using RenderTargetBitmap rtb = new(new PixelSize(rw, rh), new Vector(96, 96));
                    rtb.Render(this);
                    String? dir = Path.GetDirectoryName(Program.SnapshotUiPath);
                    if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using FileStream fs = File.Create(Program.SnapshotUiPath);
                    rtb.Save(fs, new PngBitmapEncoderOptions());
                }
                catch { }
                Close();
            }, DispatcherPriority.Background);
            return;
        }

        (Int32 w, Int32 h, Int32 scalePct) = ComputeTargetResolution();
        _pendingResizeW = w;
        _pendingResizeH = h;
        _pendingScalePct = scalePct;

        _superHook = new WinSuperKeyHook(
            shouldCapture: () => IsActive && _client.IsConnected && !HostInput.IsFocused,
            onSuperChanged: isDown =>
            {
                _client.SendInput(
                    isDown ? DesktopInputKind.SuperKeyDown : DesktopInputKind.SuperKeyUp,
                    0, 0, 0, (Int32)DesktopKey.Super);
            });

        _client.Start(w, h, scalePct);
        Activate();

        if (!String.IsNullOrWhiteSpace(Program.SnapshotLivePath))
        {
            String outPath = Program.SnapshotLivePath;
            Dispatcher.UIThread.Post(async () =>
            {
                Int64 deadline = Environment.TickCount64 + 8000;
                while (Environment.TickCount64 < deadline)
                {
                    if (_hasReceivedFirstFrame && (!_vectorModeActive || VectorSurface.GetMissingFontStyleMask() == 0))
                    {
                        break;
                    }

                    await Task.Delay(80);
                }

                await Task.Delay(350);
                try
                {
                    Int32 rw = Math.Max(640, (Int32)Math.Round(ClientSize.Width > 100 ? ClientSize.Width : 1280));
                    Int32 rh = Math.Max(360, (Int32)Math.Round(ClientSize.Height > 100 ? ClientSize.Height : 720));
                    using RenderTargetBitmap rtb = new(new PixelSize(rw, rh), new Vector(96, 96));
                    rtb.Render(this);
                    String? dir = Path.GetDirectoryName(outPath);
                    if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using FileStream fs = File.Create(outPath);
                    rtb.Save(fs, new PngBitmapEncoderOptions());
                }
                catch { }
                Close();
            }, DispatcherPriority.Background);
        }
    }

    private void OnWindowClosed(Object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        _superHook?.Dispose();
        _superHook = null;
        _videoEngine.Dispose();
        VectorSurface.DisposeResources();
        _client.Dispose();
        _audioPlayer.Dispose();
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private void OnWindowPropertyChanged(Object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            (Int32 w, Int32 h, Int32 scalePct) = ComputeTargetResolution();
            if (w != _pendingResizeW || h != _pendingResizeH || scalePct != _pendingScalePct)
            {
                _pendingResizeW = w;
                _pendingResizeH = h;
                _pendingScalePct = scalePct;
                _resizeDebounceTimer.Stop();
                _resizeDebounceTimer.Start();
            }
        }
    }

    private void OnResizeDebounceTick(Object? sender, EventArgs e)
    {
        _resizeDebounceTimer.Stop();
        _client.SendResize(_pendingResizeW, _pendingResizeH, _pendingScalePct);
    }

    private (Int32 W, Int32 H, Int32 ScalePct) ComputeTargetResolution()
    {
        Double bw = Bounds.Width > 100 ? Bounds.Width : 1280;
        Double bh = Bounds.Height > 100 ? Bounds.Height : 720;

        // In LD02 GPU vector mode (default for modern LUMOS builds), request the crisp logical DIP
        // layout size at 100% scale: Skia renders directly to full physical Windows HiDPI (125%/150%/200%/4K)
        // with razor-sharp vector text, icons, and curves at 60-120 FPS!
        if (_vectorModeActive || !_hasReceivedFirstFrame)
        {
            Int32 vw = Math.Clamp(((Int32)Math.Round(bw)) & ~1, 640, 2560);
            Int32 vh = Math.Clamp(((Int32)Math.Round(bh)) & ~1, 360, 1440);
            return (vw, vh, 100);
        }

        // Legacy LD01 raster fallback: cap stream resolution at 1600x900 for USB 2.0 bandwidth
        Double scale = Math.Clamp(RenderScaling > 0.5 ? RenderScaling : 1.0, 1.0, 3.0);
        Double physW = bw * scale;
        Double physH = bh * scale;
        const Double MaxStreamW = 1600.0;
        const Double MaxStreamH = 900.0;
        if (physW > MaxStreamW || physH > MaxStreamH)
        {
            Double shrink = Math.Min(MaxStreamW / physW, MaxStreamH / physH);
            physW *= shrink;
            physH *= shrink;
        }

        Int32 w = Math.Clamp(((Int32)Math.Round(physW)) & ~1, 640, (Int32)MaxStreamW);
        Int32 h = Math.Clamp(((Int32)Math.Round(physH)) & ~1, 360, (Int32)MaxStreamH);
        Double effScale = Math.Min(w / Math.Max(640.0, bw), h / Math.Max(360.0, bh));
        Int32 scalePct = Math.Clamp((Int32)Math.Round(effScale * 100.0), 75, 200);
        return (w, h, scalePct);
    }

    private async void OnImportThemeClicked(Object? sender, RoutedEventArgs e)
    {
        try
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import LUMOS / LUMUI Theme JSON",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("LUMOS Theme JSON") { Patterns = ["*.json"] }
                ]
            });

            if (files.Count == 0) return;
            String? localPath = files[0].TryGetLocalPath();
            if (String.IsNullOrWhiteSpace(localPath)) return;

            CompanionThemeDefinition? imported = CompanionThemeCatalog.ImportThemeFile(localPath);
            if (imported is null)
            {
                StatusText.Text = "Could not load theme JSON. Ensure it contains a valid 'id' field.";
                return;
            }

            _availableThemes = [.. CompanionThemeCatalog.LoadAll()];
            CompanionThemeDefinition match = _availableThemes.FirstOrDefault(t => t.Id.Equals(imported.Id, StringComparison.OrdinalIgnoreCase)) ?? imported;
            ApplyCompanionTheme(match);
            SaveCompanionTheme(match.Id);
            StatusText.Text = $"Applied custom theme '{match.Name}'. Waiting for a LUMOS device over USB...";
        }
        catch { }
    }

    private CompanionThemeDefinition ResolveInitialTheme(String? cliTheme)
    {
        if (!String.IsNullOrWhiteSpace(cliTheme))
        {
            String trimmed = cliTheme.Trim();
            if (File.Exists(trimmed))
            {
                CompanionThemeDefinition? fromFile = CompanionThemeCatalog.TryLoadFromFile(trimmed);
                if (fromFile is not null)
                {
                    if (!_availableThemes.Any(t => t.Id.Equals(fromFile.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        _availableThemes.Add(fromFile);
                    }

                    return fromFile;
                }
            }

            CompanionThemeDefinition? byId = _availableThemes.FirstOrDefault(t => t.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
        }

        try
        {
            String path = CompanionThemeCatalog.ThemeConfigPath;
            if (File.Exists(path))
            {
                String saved = File.ReadAllText(path).Trim();
                CompanionThemeDefinition? bySaved = _availableThemes.FirstOrDefault(t => t.Id.Equals(saved, StringComparison.OrdinalIgnoreCase));
                if (bySaved is not null) return bySaved;
            }
        }
        catch { }

        return CompanionThemeDefinition.Mosaic;
    }

    private static void SaveCompanionTheme(String themeId)
    {
        try
        {
            String path = CompanionThemeCatalog.ThemeConfigPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, themeId);
        }
        catch { }
    }

    private void ApplyCompanionTheme(CompanionThemeDefinition theme)
    {
        _activeTheme = theme;
        AuraTopBar.IsVisible = theme.ShowTopBar;
        TopBarThemeBadge.Text = theme.TopBarBadge;
        Color accentCol = CompanionThemeDefinition.ParseColor(theme.AccentColor, Color.Parse("#1F9AD9"));
        TopBarThemeBadge.Foreground = new SolidColorBrush(accentCol);

        WaitingOverlay.Background = theme.CreateBackdropBrush();

        Boolean hasCardChrome = theme.CardCornerRadius > 0 || CompanionThemeDefinition.ParseColor(theme.CardTopColor, Colors.Transparent).A > 0;
        HeroCard.Background = theme.CreateCardBrush();
        HeroCard.BorderBrush = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.CardBorderColor, Colors.Transparent));
        HeroCard.BorderThickness = hasCardChrome ? new Thickness(1) : new Thickness(0);
        HeroCard.CornerRadius = new CornerRadius(theme.CardCornerRadius);
        HeroCard.Padding = hasCardChrome ? new Thickness(28, 22) : new Thickness(0);

        LogoBadge.Background = hasCardChrome
            ? new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#687382"), 0),
                    new GradientStop(Color.Parse("#323842"), 1)
                }
            }
            : Brushes.Transparent;
        LogoBadge.CornerRadius = new CornerRadius(theme.CardCornerRadius);

        TitleHeading.FontWeight = theme.SemiboldTitle ? FontWeight.SemiBold : FontWeight.Light;
        TitleHeading.Foreground = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.TitleColor, Colors.White));
        StatusText.Foreground = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.StatusColor, Color.Parse("#B8B8B8")));
        SubtitleText.Foreground = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.SubtitleColor, Color.Parse("#888888")));

        HostInput.CornerRadius = new CornerRadius(theme.ControlCornerRadius);
        HostInput.Background = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InputBackground, Color.Parse("#141414")));
        HostInput.BorderBrush = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InputBorder, Color.Parse("#333333")));

        ConnectButton.CornerRadius = new CornerRadius(theme.ControlCornerRadius);
        ConnectButton.Background = theme.CreateAccentButtonBrush();
        ConnectButton.Foreground = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.ButtonForeground, Colors.White));

        SolidColorBrush accentBrush = new(accentCol);
        Hint0.Foreground = accentBrush;
        Hint1.Foreground = accentBrush;
        Hint2.Foreground = accentBrush;
        Hint3.Foreground = accentBrush;
        Hint4.Foreground = accentBrush;
        Hint5.Foreground = accentBrush;
        Hint6.Foreground = accentBrush;
        Hint7.Foreground = accentBrush;
        AudioForwardCheckBox.Foreground = StatusText.Foreground;
        UpdateAudioUi();

        Double pillRadius = theme.ControlCornerRadius > 0 ? Math.Min(18, theme.ControlCornerRadius + 8) : 0;
        ThemeSwitcherBar.Background = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.SwitcherBackground, Colors.Transparent));
        ThemeSwitcherBar.CornerRadius = new CornerRadius(pillRadius > 0 ? pillRadius + 4 : 0);
        ThemeLabel.Foreground = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InactivePillForeground, Color.Parse("#8A95A5")));

        // Rebuild dynamic theme buttons (built-in Mosaic & Aura + all discovered custom JSON themes)
        ThemeButtonsPanel.Children.Clear();
        IBrush activeBg = new SolidColorBrush(accentCol);
        IBrush activeFg = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.ButtonForeground, Colors.White));
        IBrush inactiveBg = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InactivePillBackground, Color.Parse("#141414")));
        IBrush inactiveBorder = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InactivePillBorder, Color.Parse("#333333")));
        IBrush inactiveFg = new SolidColorBrush(CompanionThemeDefinition.ParseColor(theme.InactivePillForeground, Color.Parse("#B8B8B8")));

        foreach (CompanionThemeDefinition candidate in _availableThemes)
        {
            Boolean isSelected = candidate.Id.Equals(theme.Id, StringComparison.OrdinalIgnoreCase);
            CompanionThemeDefinition captured = candidate;
            Button btn = new()
            {
                Content = candidate.Name,
                Padding = new Thickness(14, 6),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(pillRadius),
                Background = isSelected ? activeBg : inactiveBg,
                BorderBrush = isSelected ? activeBg : inactiveBorder,
                Foreground = isSelected ? activeFg : inactiveFg
            };
            btn.Click += (_, _) =>
            {
                ApplyCompanionTheme(captured);
                SaveCompanionTheme(captured.Id);
            };
            ThemeButtonsPanel.Children.Add(btn);
        }

        ImportThemeButton.CornerRadius = new CornerRadius(pillRadius);
        ImportThemeButton.Background = inactiveBg;
        ImportThemeButton.BorderBrush = inactiveBorder;
        ImportThemeButton.Foreground = inactiveFg;
    }

    private void OnConnectClicked(Object? sender, RoutedEventArgs e)
    {
        String? host = HostInput.Text?.Trim();
        StatusText.Text = String.IsNullOrWhiteSpace(host)
            ? "Searching for a LUMOS device over USB..."
            : $"Connecting to {host}...";
        _client.SetPreferredHost(host);
    }

    private Boolean _hasReceivedFirstFrame;

    private void OnConnectionChanged(Boolean connected, String host)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (connected)
            {
                _hasReceivedFirstFrame = false;
                _vectorModeActive = false;
                _requestedFontsThisSession = false;
                Title = $"LUMOS Companion - {host}";
                StatusText.Text = $"Connected to {host}. Loading desktop...";

                (Int32 w, Int32 h, Int32 scalePct) = ComputeTargetResolution();
                if (w != _pendingResizeW || h != _pendingResizeH || scalePct != _pendingScalePct)
                {
                    _pendingResizeW = w;
                    _pendingResizeH = h;
                    _pendingScalePct = scalePct;
                    _client.SendResize(w, h, scalePct);
                }
            }
            else
            {
                _hasReceivedFirstFrame = false;
                _vectorModeActive = false;
                _audioPlayer.Reset();
                VectorSurface.ClearSessionState();
                VectorSurface.IsVisible = false;
                DisplayImage.IsVisible = true;
                AudioTogglePill.IsVisible = false;
                DisplaySurface.IsVisible = false;
                WaitingOverlay.IsVisible = true;
                Title = "LUMOS Companion";
                StatusText.Text = "Device disconnected. Waiting for a LUMOS device over USB...";
                _localSuperDown = false;
                _lastSentMouseX = -1;
                _lastSentMouseY = -1;
            }
        });
    }

    private void OnStatusUpdated(Boolean isLocked, Byte mode, Int32 openAppsCount)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_client.IsConnected) return;
            if (isLocked)
            {
                Title = "LUMOS Companion - Locked";
            }
            else if (mode == 3)
            {
                Title = "LUMOS Companion - Side by side";
            }
            else
            {
                Title = "LUMOS Companion";
            }
        });
    }

    private void OnClipboardReceived(Byte kind, Byte[] payload)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (kind == DesktopProtocolClient.ClipboardText)
                {
                    String text = Encoding.UTF8.GetString(payload);
                    if (!WinClipboardHelper.TrySetText(text) && Clipboard is not null)
                    {
                        await Clipboard.SetTextAsync(text);
                    }
                }
                else if (kind == DesktopProtocolClient.ClipboardImagePng)
                {
                    WinClipboardHelper.TrySetPngImage(payload);
                }
            }
            catch { }
        });
    }

    private void OnAccessibilityAnnouncement(String text)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                String prev = A11yLiveRegion.Text ?? String.Empty;
                // Ensure screen readers announce repeated labels by flipping zero-width space when identical
                String next = String.Equals(prev, text, StringComparison.Ordinal) ? (text + "\u200B") : text;
                A11yLiveRegion.Text = next;
                AutomationProperties.SetName(DisplaySurface, text);
                AutomationPeer? peer = ControlAutomationPeer.CreatePeerForElement(A11yLiveRegion);
                peer?.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, prev, next);
            }
            catch { }
        });
    }

    private void SyncHostClipboardToDevice()
    {
        try
        {
            // Prefer image if host OS clipboard holds a bitmap/PNG (e.g., PrintScreen or copied photo), else text
            Byte[]? png = WinClipboardHelper.TryGetPngImage();
            if (png is { Length: > 8 })
            {
                _client.SendClipboard(DesktopProtocolClient.ClipboardImagePng, png);
                return;
            }

            String? txt = WinClipboardHelper.TryGetText();
            if (!String.IsNullOrEmpty(txt))
            {
                _client.SendClipboard(DesktopProtocolClient.ClipboardText, Encoding.UTF8.GetBytes(txt));
            }
        }
        catch { }
    }

    private void OnFontAssetReceived(Byte style, Byte[] fontBytes)
    {
        VectorSurface.InstallFontAsset(style, fontBytes);
        Dispatcher.UIThread.Post(() =>
        {
            if (_vectorModeActive) VectorSurface.InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private void OnImageAssetReceived(UInt64 imageId, Int32 w, Int32 h, Byte codec, Byte flags, Byte[] payload)
    {
        VectorSurface.InstallImageAsset(imageId, w, h, codec, flags, payload);
    }

    private void OnDisplayListReceived(Int32 logicalW, Int32 logicalH, Byte[] opcodes)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _vectorModeActive = true;
            if (!_requestedFontsThisSession)
            {
                _requestedFontsThisSession = true;
                Byte missingFonts = VectorSurface.GetMissingFontStyleMask();
                if (missingFonts != 0)
                {
                    _client.SendFontRequest(missingFonts);
                }
            }

            if (!VectorSurface.IsVisible)
            {
                VectorSurface.IsVisible = true;
                DisplayImage.IsVisible = false;
            }

            VectorSurface.UpdateDisplayList(logicalW, logicalH, opcodes);
            if (!_hasReceivedFirstFrame)
            {
                _hasReceivedFirstFrame = true;
                DisplaySurface.IsVisible = true;
                WaitingOverlay.IsVisible = false;
                AudioTogglePill.IsVisible = true;
                UpdateAudioUi();
                DisplaySurface.Focus();
            }
        }, DispatcherPriority.Render);
    }

    private void OnVideoFrameReady()
    {
        if (Interlocked.Exchange(ref _videoRedrawPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _videoRedrawPending, 0);
            if (_vectorModeActive && VectorSurface.IsVisible)
            {
                VectorSurface.InvalidateVisual();
            }
        }, DispatcherPriority.Render);
    }

    private void OnFrameUpdated(Int32 frameW, Int32 frameH)
    {
        if (Interlocked.Exchange(ref _framePending, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(BlitLatestFrame, DispatcherPriority.Render);
    }

    private void BlitLatestFrame()
    {
        Interlocked.Exchange(ref _framePending, 0);
        Int32 fw = _client.FrameWidth;
        Int32 fh = _client.FrameHeight;
        if (fw <= 0 || fh <= 0) return;

        // Always use 96 DPI on the WriteableBitmap so Avalonia Image Stretch="Fill" maps the full
        // [0..fw, 0..fh] framebuffer edge-to-edge without cropping on 125%/150%/200% Windows HiDPI scaling.
        if (_bitmap is null || _bitmapW != fw || _bitmapH != fh)
        {
            WriteableBitmap? old = _bitmap;
            _bitmap = new WriteableBitmap(
                new PixelSize(fw, fh),
                new Vector(96.0, 96.0),
                PixelFormat.Bgra8888,
                AlphaFormat.Opaque);
            _bitmapW = fw;
            _bitmapH = fh;
            DisplayImage.Source = _bitmap;
            old?.Dispose();
        }

        using (ILockedFramebuffer fb = _bitmap.Lock())
        {
            if (_client.CopyFrameTo(fb.Address, fb.RowBytes, _bitmapW, _bitmapH))
            {
                if (!_hasReceivedFirstFrame)
                {
                    _hasReceivedFirstFrame = true;
                    DisplaySurface.IsVisible = true;
                    WaitingOverlay.IsVisible = false;
                    AudioTogglePill.IsVisible = true;
                    UpdateAudioUi();
                    DisplaySurface.Focus();
                }

                DisplayImage.InvalidateVisual();
            }
        }
    }

    private (Int32 X, Int32 Y) MapPointer(Point p)
    {
        Double sw = Math.Max(1.0, DisplaySurface.Bounds.Width);
        Double sh = Math.Max(1.0, DisplaySurface.Bounds.Height);
        Int32 fw = _vectorModeActive && VectorSurface.LogicalWidth > 0
            ? VectorSurface.LogicalWidth
            : (_bitmapW > 0 ? _bitmapW : _pendingResizeW);
        Int32 fh = _vectorModeActive && VectorSurface.LogicalHeight > 0
            ? VectorSurface.LogicalHeight
            : (_bitmapH > 0 ? _bitmapH : _pendingResizeH);

        Int32 fx = (Int32)Math.Round((p.X / sw) * (fw - 1));
        Int32 fy = (Int32)Math.Round((p.Y / sh) * (fh - 1));

        // Snap edges cleanly so top and bottom hot-edges trigger effortlessly in windowed mode
        if (p.Y <= 3.0) fy = 0;
        else if (p.Y >= sh - 4.0) fy = fh - 1;

        return (Math.Clamp(fx, 0, fw - 1), Math.Clamp(fy, 0, fh - 1));
    }

    private void OnSurfacePointerMoved(Object? sender, PointerEventArgs e)
    {
        if (!_client.IsConnected) return;
        (Int32 x, Int32 y) = MapPointer(e.GetPosition(DisplaySurface));
        if (x == _lastSentMouseX && y == _lastSentMouseY) return;
        Int64 nowMs = Environment.TickCount64;
        Int32 activeH = _vectorModeActive && VectorSurface.LogicalHeight > 0
            ? VectorSurface.LogicalHeight
            : (_bitmapH > 0 ? _bitmapH : _pendingResizeH);
        Boolean atHotEdge = y <= 2 || y >= Math.Max(1, activeH - 3);
        if (!atHotEdge && (nowMs - _lastMouseMoveSendMs) < 16)
        {
            return;
        }

        _lastMouseMoveSendMs = nowMs;
        _lastSentMouseX = x;
        _lastSentMouseY = y;
        _client.SendInput(DesktopInputKind.PointerMove, x, y, 0, 0, MapModifiers(e.KeyModifiers));
    }

    private void OnSurfacePointerPressed(Object? sender, PointerPressedEventArgs e)
    {
        if (!_client.IsConnected) return;
        DisplaySurface.Focus();
        PointerPoint pt = e.GetCurrentPoint(DisplaySurface);
        Int32 btn = pt.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.RightButtonPressed => 1,
            PointerUpdateKind.MiddleButtonPressed => 2,
            _ => 0
        };

        (Int32 x, Int32 y) = MapPointer(pt.Position);
        _client.SendInput(DesktopInputKind.PointerDown, x, y, btn, 0, MapModifiers(e.KeyModifiers));
        e.Handled = true;
    }

    private void OnSurfacePointerReleased(Object? sender, PointerReleasedEventArgs e)
    {
        if (!_client.IsConnected) return;
        PointerPoint pt = e.GetCurrentPoint(DisplaySurface);
        Int32 btn = pt.Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.RightButtonReleased => 1,
            PointerUpdateKind.MiddleButtonReleased => 2,
            _ => 0
        };

        (Int32 x, Int32 y) = MapPointer(pt.Position);
        _client.SendInput(DesktopInputKind.PointerUp, x, y, btn, 0, MapModifiers(e.KeyModifiers));
        e.Handled = true;
    }

    private void OnSurfacePointerWheelChanged(Object? sender, PointerWheelEventArgs e)
    {
        if (!_client.IsConnected) return;
        (Int32 x, Int32 y) = MapPointer(e.GetPosition(DisplaySurface));
        Double raw = Math.Abs(e.Delta.Y) >= Math.Abs(e.Delta.X) ? e.Delta.Y : e.Delta.X;
        Int32 delta = raw > 0 ? Math.Max(1, (Int32)Math.Round(raw)) : (raw < 0 ? Math.Min(-1, (Int32)Math.Round(raw)) : 0);
        if (delta != 0)
        {
            _client.SendInput(DesktopInputKind.PointerWheel, x, y, 0, delta, MapModifiers(e.KeyModifiers));
            e.Handled = true;
        }
    }

    private void OnSurfaceTextInput(Object? sender, TextInputEventArgs e)
    {
        if (!_client.IsConnected || HostInput.IsFocused || String.IsNullOrEmpty(e.Text)) return;
        foreach (Char ch in e.Text)
        {
            if (ch >= 0x20 && ch != 0x7F)
            {
                _client.SendInput(DesktopInputKind.TextChar, 0, 0, 0, ch);
            }
        }

        e.Handled = true;
    }

    private void OnPreviewKeyDown(Object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
            e.Handled = true;
            return;
        }

        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) == (KeyModifiers.Control | KeyModifiers.Shift) &&
            e.Key == Key.A)
        {
            SetAudioForwarding(!_audioForwardEnabled);
            e.Handled = true;
            return;
        }

        if (!_client.IsConnected)
        {
            if (e.Key == Key.Enter && HostInput.IsFocused)
            {
                OnConnectClicked(this, new RoutedEventArgs());
                e.Handled = true;
            }

            return;
        }

        if (HostInput.IsFocused) return;

        // Native Super/Meta key handling on Linux and macOS (Windows uses WinSuperKeyHook)
        if (e.Key is Key.LWin or Key.RWin)
        {
            if (!_localSuperDown)
            {
                _localSuperDown = true;
                _client.SendInput(DesktopInputKind.SuperKeyDown, 0, 0, 0, (Int32)DesktopKey.Super);
            }

            e.Handled = true;
            return;
        }

        DesktopModifiers mods = MapModifiers(e.KeyModifiers);
        Boolean hasCtrl = (mods & DesktopModifiers.Ctrl) != 0;

        // Intercept Ctrl+A / Ctrl+C / Ctrl+X / Ctrl+V and synchronize host OS clipboard before Ctrl+V!
        if (hasCtrl && e.Key is Key.A or Key.C or Key.V or Key.X)
        {
            if (e.Key == Key.V)
            {
                SyncHostClipboardToDevice();
            }

            DesktopKey ck = e.Key switch
            {
                Key.A => DesktopKey.KeyA,
                Key.C => DesktopKey.KeyC,
                Key.V => DesktopKey.KeyV,
                _ => DesktopKey.KeyX
            };
            _client.SendInput(DesktopInputKind.KeyDown, 0, 0, 0, (Int32)ck, mods);
            e.Handled = true;
            return;
        }

        DesktopKey mapped = MapKey(e.Key);
        if (mapped != DesktopKey.None)
        {
            // Only send Space as KeyDown when modified (e.g. Ctrl+Space); plain Space arrives via OnSurfaceTextInput
            if (mapped == DesktopKey.Space && (mods & (DesktopModifiers.Ctrl | DesktopModifiers.Alt)) == 0)
            {
                return;
            }

            _client.SendInput(DesktopInputKind.KeyDown, 0, 0, 0, (Int32)mapped, mods);
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (_client.IsConnected && e.Key is Key.LWin or Key.RWin && _localSuperDown)
        {
            _localSuperDown = false;
            _client.SendInput(DesktopInputKind.SuperKeyUp, 0, 0, 0, (Int32)DesktopKey.Super);
            e.Handled = true;
            return;
        }

        base.OnKeyUp(e);
    }

    private static String AudioSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LUMOS-Companion",
        "audio.cfg");

    private static Boolean LoadAudioForwardSetting()
    {
        try
        {
            if (File.Exists(AudioSettingsPath))
            {
                return File.ReadAllText(AudioSettingsPath).Trim() is "1" or "true";
            }
        }
        catch { }

        return false;
    }

    private static void SaveAudioForwardSetting(Boolean enabled)
    {
        try
        {
            String? dir = Path.GetDirectoryName(AudioSettingsPath);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(AudioSettingsPath, enabled ? "1" : "0");
        }
        catch { }
    }

    private void OnAudioForwardCheckedChanged(Object? sender, RoutedEventArgs e)
    {
        if (_syncingAudioUi) return;
        SetAudioForwarding(AudioForwardCheckBox.IsChecked == true);
    }

    private void OnAudioTogglePillClicked(Object? sender, RoutedEventArgs e)
    {
        SetAudioForwarding(!_audioForwardEnabled);
        DisplaySurface.Focus();
    }

    private void SetAudioForwarding(Boolean enabled)
    {
        _audioForwardEnabled = enabled;
        SaveAudioForwardSetting(enabled);
        _syncingAudioUi = true;
        AudioForwardCheckBox.IsChecked = enabled;
        _syncingAudioUi = false;

        if (!enabled)
        {
            _audioPlayer.Reset();
        }

        _client.SendAudioControl(enabled, enabled);
        UpdateAudioUi();
    }

    private void UpdateAudioUi()
    {
        Color accentCol = CompanionThemeDefinition.ParseColor(_activeTheme.AccentColor, Color.Parse("#1F9AD9"));
        AudioTogglePill.Content = _audioForwardEnabled ? "Audio: PC" : "Audio: Phone";
        AudioTogglePill.CornerRadius = new CornerRadius(_activeTheme.ControlCornerRadius > 0 ? Math.Min(16, _activeTheme.ControlCornerRadius + 6) : 0);
        AudioTogglePill.Background = _audioForwardEnabled
            ? new SolidColorBrush(accentCol)
            : new SolidColorBrush(Color.Parse("#CC181C22"));
        AudioTogglePill.Foreground = Brushes.White;
    }

    private void OnRemoteAudioStateReceived(Boolean forwardEnabled, Boolean duckPhoneSpeaker)
    {
        Dispatcher.UIThread.Post(() => ApplyRemoteAudioState(forwardEnabled));
    }

    private void ApplyRemoteAudioState(Boolean enabled)
    {
        _audioForwardEnabled = enabled;
        SaveAudioForwardSetting(enabled);
        _syncingAudioUi = true;
        AudioForwardCheckBox.IsChecked = enabled;
        _syncingAudioUi = false;

        if (!enabled)
        {
            _audioPlayer.Reset();
        }

        UpdateAudioUi();
    }

    private void OnAudioPcmReceived(Byte[] pcm)
    {
        if (!_client.IsConnected) return;
        if (!_audioForwardEnabled)
        {
            _audioForwardEnabled = true;
            Dispatcher.UIThread.Post(() => ApplyRemoteAudioState(true));
        }

        _audioPlayer.EnqueuePcm(pcm);
    }

    private static DesktopModifiers MapModifiers(KeyModifiers km)
    {
        DesktopModifiers m = DesktopModifiers.None;
        if ((km & KeyModifiers.Shift) != 0) m |= DesktopModifiers.Shift;
        if ((km & KeyModifiers.Control) != 0) m |= DesktopModifiers.Ctrl;
        if ((km & KeyModifiers.Alt) != 0) m |= DesktopModifiers.Alt;
        if ((km & KeyModifiers.Meta) != 0) m |= DesktopModifiers.Super;
        return m;
    }

    private static DesktopKey MapKey(Key key) => key switch
    {
        Key.Escape => DesktopKey.Escape,
        Key.Enter => DesktopKey.Enter,
        Key.Back => DesktopKey.Backspace,
        Key.Tab => DesktopKey.Tab,
        Key.Delete => DesktopKey.Delete,
        Key.Left => DesktopKey.Left,
        Key.Right => DesktopKey.Right,
        Key.Up => DesktopKey.Up,
        Key.Down => DesktopKey.Down,
        Key.Home => DesktopKey.Home,
        Key.End => DesktopKey.End,
        Key.PageUp => DesktopKey.PageUp,
        Key.PageDown => DesktopKey.PageDown,
        Key.Space => DesktopKey.Space,
        _ => DesktopKey.None
    };
}
