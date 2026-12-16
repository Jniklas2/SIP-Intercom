using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SipIntercom.Core;
using SIPSorceryMedia.Abstractions;

namespace SipIntercom.App;

public partial class MainWindow : Window
{
    private readonly IntercomPhone _phone;
    private readonly IntercomConfig _config;
    private readonly bool _videoAvailable;
    private readonly Ringtone _ringtone;
    private readonly DoNotDisturb _dnd;
    private DateTime _lastEventTime;
    private readonly System.Windows.Threading.DispatcherTimer _dndTimer;

    private WriteableBitmap? _videoBitmap;
    private VideoFrame? _pendingFrame;
    private int _renderScheduled;

    private readonly CallToast? _toast;
    private readonly Action<string> _toastHandler;

    public MainWindow(IntercomPhone phone, IntercomConfig config, bool videoAvailable, DoNotDisturb dnd, CallToast? toast = null)
    {
        InitializeComponent();
        _toast = toast;
        _toastHandler = action => Dispatcher.BeginInvoke(() => OnToastAction(action));
        if (_toast != null) _toast.Activated += _toastHandler;
        _dnd = dnd;
        _dnd.Changed += OnDndChanged;
        // The schedule switches on and off by itself: refresh the display every half minute.
        _dndTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _dndTimer.Tick += (_, _) =>
        {
            ShowDnd();
            // "Aufgelegt" and the like only for a minute.
            if (LastEventText.Text.Length > 0 && DateTime.UtcNow - _lastEventTime > TimeSpan.FromMinutes(1)) LastEventText.Text = "";
        };
        _dndTimer.Start();
        Loaded += (_, _) => ShowDnd();

        _phone = phone;
        _config = config;
        _videoAvailable = videoAvailable;
        _ringtone = new Ringtone(config.Ui.RingtoneFile);

        _phone.RegistrationChanged += (state, detail) => Dispatcher.BeginInvoke(() => ShowRegistration(state, detail));
        _phone.IncomingCall += caller => Dispatcher.BeginInvoke(() => ShowRinging(caller));
        _phone.CallConnected += caller => Dispatcher.BeginInvoke(() => ShowCall(caller));
        _phone.CallEnded += reason => Dispatcher.BeginInvoke(() => ShowIdle(reason));
        _phone.VideoFrameReceived += OnVideoFrame;
        _phone.VideoStatusChanged += status => Dispatcher.BeginInvoke(() => ShowVideoStatus(status));

        Closing += (_, e) =>
        {
            // The X button only hides the window; the program keeps running in the tray.
            // A ringing or active call is ended, as before.
            _ringtone.Stop();
            if (_phone.State != CallState.Idle)
            {
                _phone.Hangup();
            }

            if (!_allowClose)
            {
                e.Cancel = true;
                Hide();
                HiddenToTray?.Invoke();
            }
        };
    }

    private bool _allowClose;

    /// <summary>Raised when the X button hid the window instead of closing it.</summary>
    public event Action? HiddenToTray;

    /// <summary>Really closes the window (exit or new settings).</summary>
    public void CloseForGood()
    {
        _dndTimer.Stop();
        if (_toast != null)
        {
            _toast.Activated -= _toastHandler;
            _toast.Remove();
        }
        _dnd.Changed -= OnDndChanged;
        _allowClose = true;
        Close();
    }

    /// <summary>Shows the window from the tray.</summary>
    public void ShowFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void ShowRegistration(RegistrationState state, string? detail)
    {
        RegistrationDot.Fill = state switch
        {
            RegistrationState.Registered => Brushes.LimeGreen,
            RegistrationState.Registering => Brushes.Gold,
            RegistrationState.Failed => Brushes.Red,
            _ => Brushes.Gray,
        };
        RegistrationText.Text = state switch
        {
            RegistrationState.Registered => detail ?? "Angemeldet",
            RegistrationState.Registering => detail ?? "Anmeldung …",
            RegistrationState.Failed => $"Anmeldung fehlgeschlagen: {detail}",
            _ => detail ?? "Nicht angemeldet",
        };
    }

    private void ShowRinging(CallerInfo caller)
    {
        RingingName.Text = caller.DisplayName;
        AcceptButton.IsEnabled = true;
        RejectButton.IsEnabled = true;
        SetPanel(RingingPanel);
        if (_dnd.IsActive)
        {
            // "Nicht stören" (silent): no ringtone and the window stays where it is; a Windows notification offers
            // to answer. Without notifications (switched off) the window comes up as usual.
            CallStatusText.Text = _dnd.Describe() ?? "";
            if (_toast != null) _toast.Show(caller.DisplayName, _dnd.Describe());
            else BringToFront();
        }
        else
        {
            BringToFront();
            _ringtone.Start();
        }
    }

    private void OnToastAction(string action)
    {
        if (RingingPanel.Visibility != Visibility.Visible) return; // the call is already over
        switch (action)
        {
            case "accept":
                BringToFront();
                Accept_Click(this, new RoutedEventArgs());
                break;
            case "reject":
                Reject_Click(this, new RoutedEventArgs());
                break;
            default:
                BringToFront();
                break;
        }
    }

    private void OnDndChanged() => Dispatcher.BeginInvoke(ShowDnd);

    private void ShowDnd()
    {
        var text = _dnd.Describe();
        DndButton.Visibility = _dnd.Allowed ? Visibility.Visible : Visibility.Collapsed;
        DndButton.Content = text == null ? "🔕  Nicht stören" : "🔕  " + text;
        DndButton.Background = text == null
            ? new SolidColorBrush(Color.FromRgb(0x37, 0x47, 0x4F))
            : new SolidColorBrush(Color.FromRgb(0xEF, 0x6C, 0x00));
        DndText.Text = text == null ? "" : _dnd.Mode == DoNotDisturbMode.Reject ? "Anrufe werden abgewiesen" : "Anrufe kommen ohne Klingelton";
        DndText.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnDndClick(object sender, RoutedEventArgs e) => DoNotDisturbMenu.Open(DndButton, _dnd);

    private void ShowCall(CallerInfo caller)
    {
        _ringtone.Stop();
        _toast?.Remove();
        CallName.Text = caller.DisplayName;
        MuteButton.IsChecked = false;
        DoorButton.IsEnabled = true;
        CallStatusText.Text = "";
        VideoImage.Source = null;
        _videoBitmap = null;
        NoVideoText.Text = _videoAvailable ? "Warte auf Video …" : "Video nicht verfügbar (FFmpeg fehlt)";
        NoVideoText.Visibility = Visibility.Visible;
        SetPanel(CallPanel);
    }

    private void ShowVideoStatus(VideoStatus status)
    {
        if (CallPanel.Visibility != Visibility.Visible || _videoBitmap != null)
        {
            return; // Not in a call any more, or the picture is already shown.
        }

        string? text = status switch
        {
            VideoStatus.NotNegotiated => "Kein Video: Die Sprechstelle bzw. FreePBX sendet kein Video (Details im Log).",
            VideoStatus.Waiting => "Warte auf Video …",
            VideoStatus.NoData => "Kein Video empfangen. Firewall/Netzwerk und FreePBX-Videoeinstellungen prüfen (Details im Log).",
            VideoStatus.NotDecodable => "Video kommt an, kann aber nicht angezeigt werden (Details im Log).",
            _ => null,
        };

        if (text != null)
        {
            NoVideoText.Text = text;
            NoVideoText.Visibility = Visibility.Visible;
        }
    }

    private void ShowIdle(string reason)
    {
        _ringtone.Stop();
        _toast?.Remove();
        LastEventText.Text = $"{DateTime.Now:HH:mm}  {reason}";
        _lastEventTime = DateTime.UtcNow;
        VideoImage.Source = null;
        _videoBitmap = null;
        SetPanel(IdlePanel);
        Topmost = false;

        // Back to how it was before the call: in the tray or minimized.
        var restore = _restoreAfterCall;
        _restoreAfterCall = RestoreState.None;
        if (restore == RestoreState.Hidden)
        {
            Hide();
        }
        else if (restore == RestoreState.Minimized)
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void SetPanel(FrameworkElement panel)
    {
        IdlePanel.Visibility = panel == IdlePanel ? Visibility.Visible : Visibility.Collapsed;
        RingingPanel.Visibility = panel == RingingPanel ? Visibility.Visible : Visibility.Collapsed;
        CallPanel.Visibility = panel == CallPanel ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>How the window was before a call brought it to the front; restored after hanging up.</summary>
    private enum RestoreState { None, Hidden, Minimized }

    private RestoreState _restoreAfterCall;

    private void BringToFront()
    {
        if (!IsVisible)
        {
            _restoreAfterCall = RestoreState.Hidden;
            Show();
        }
        else if (WindowState == WindowState.Minimized)
        {
            _restoreAfterCall = RestoreState.Minimized;
        }
        else
        {
            _restoreAfterCall = RestoreState.None;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Topmost = _config.Ui.TopmostDuringCall;
        Activate();
        Focus();
    }

    private async void Accept_Click(object sender, RoutedEventArgs e)
    {
        AcceptButton.IsEnabled = false;
        RejectButton.IsEnabled = false;
        _ringtone.Stop();

        if (!await _phone.AcceptAsync())
        {
            // CallEnded switches back to the idle view.
            AcceptButton.IsEnabled = true;
            RejectButton.IsEnabled = true;
        }
    }

    private void Reject_Click(object sender, RoutedEventArgs e)
    {
        _ringtone.Stop();
        _phone.Reject();
    }

    private void Hangup_Click(object sender, RoutedEventArgs e) => _phone.Hangup();

    private void Mute_Click(object sender, RoutedEventArgs e) =>
        _phone.SetMuted(MuteButton.IsChecked == true);

    private async void Door_Click(object sender, RoutedEventArgs e)
    {
        DoorButton.IsEnabled = false;
        CallStatusText.Text = "Tür wird geöffnet …";
        try
        {
            bool sent = await _phone.OpenDoorAsync();
            CallStatusText.Text = sent
                ? $"Tür-Code gesendet ({DateTime.Now:HH:mm:ss})"
                : "Tür-Code konnte nicht gesendet werden. Door.DtmfMode prüfen (siehe Log).";
        }
        catch (Exception ex)
        {
            CallStatusText.Text = $"Fehler beim Senden des Tür-Codes: {ex.Message}";
        }
        finally
        {
            DoorButton.IsEnabled = true;
        }
    }

    /// <summary>Called on a background thread for every decoded frame; renders the newest one.</summary>
    private void OnVideoFrame(VideoFrame frame)
    {
        _pendingFrame = frame;
        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(RenderPendingFrame);
        }
    }

    private void RenderPendingFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);
        var frame = Interlocked.Exchange(ref _pendingFrame, null);
        if (frame == null || CallPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        PixelFormat format = frame.PixelFormat switch
        {
            VideoPixelFormatsEnum.Bgra => PixelFormats.Bgra32,
            VideoPixelFormatsEnum.Rgb => PixelFormats.Rgb24,
            _ => PixelFormats.Bgr24,
        };

        if (_videoBitmap == null || _videoBitmap.PixelWidth != frame.Width ||
            _videoBitmap.PixelHeight != frame.Height || _videoBitmap.Format != format)
        {
            _videoBitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, format, null);
            VideoImage.Source = _videoBitmap;
            NoVideoText.Visibility = Visibility.Collapsed;
        }

        int needed = frame.Stride * (frame.Height - 1) + frame.Width * (format.BitsPerPixel / 8);
        if (frame.Buffer.Length < needed)
        {
            return;
        }

        _videoBitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Buffer, frame.Stride, 0);
    }
}
