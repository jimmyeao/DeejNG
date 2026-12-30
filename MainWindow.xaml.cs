using DeejNG.Classes;
using DeejNG.Core.Configuration;
using DeejNG.Core.Interfaces;
using DeejNG.Core.Services;
using DeejNG.Dialogs;
using DeejNG.Infrastructure.System;
using DeejNG.Models;
using DeejNG.Services;
using DeejNG.Views;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;

namespace DeejNG
{
    public partial class MainWindow : Window
    {
        #region Public Fields

        public List<ChannelControl> _channelControls = new();

        #endregion Public Fields

        #region Private Fields

        private const float INLINE_MUTE_TRIGGER = 9999f;

        // Object pools to reduce allocations (UNUSED - can be removed)
        private readonly Queue<List<AudioTarget>> _audioTargetListPool = new();

        private readonly HashSet<string> _cachedMappedApplications = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly MMDeviceEnumerator _deviceEnumerator = new();

        // New Manager Fields
        private readonly DeviceCacheManager _deviceManager;

        // Inline mute support (triggered by 9999 value from hardware)
        private readonly HashSet<int> _inlineMutedChannels = new HashSet<int>();

        private readonly IOverlayService _overlayService;

        private readonly IPowerManagementService _powerManagementService;

        private readonly ProfileManager _profileManager;

        private readonly SerialConnectionManager _serialManager;

        private readonly WebSocketConnectionManager _wsManager;

        // Tracks the last volume/mute state sent to the WS device for change detection
        private int[] _lastWsVols;
        private bool[] _lastWsMutes;

        // Throttle VU sends to ~10Hz to avoid flooding the socket
        private DateTime _lastWsVuSend = DateTime.MinValue;
        private static readonly TimeSpan WsVuInterval = TimeSpan.FromMilliseconds(100);

        // Suppress poll-based sync briefly after receiving a device snapshot,
        // so Windows audio has time to settle before we re-read and potentially bounce back
        private DateTime _lastWsReceiveTime = DateTime.MinValue;
        private static readonly TimeSpan WsReceiveSuppressWindow = TimeSpan.FromMilliseconds(500);
        // After connecting, the first update from the device tells us where its encoders actually
        // sit (which may differ from what we sent). We store that as the baseline and skip applying
        // it to Windows — only subsequent changes (encoder-moved deltas) are applied.
        private bool _wsCalibrated = false;

        // Tracks the last device-reported absolute volumes (0–100) as the authoritative baseline.
        // The sync timer uses these (not Windows read-back) for comparison.
        private int[] _wsDeviceAppliedVols;

        // Tracks which named-app targets currently have a running audio session.
        // Used by the WS sync timer to detect newly started apps and apply remembered volume.
        private readonly HashSet<string> _knownRunningSessions = new(StringComparer.OrdinalIgnoreCase);

        // Throttle persisting last-known volumes to disk (not every encoder tick)
        private DateTime _lastLkvFlush = DateTime.MinValue;
        private static readonly TimeSpan LkvFlushInterval = TimeSpan.FromSeconds(5);

        // WebSocket message coalescing: device sends snapshots at ≤20 Hz — only process the latest
        private volatile int[] _pendingWsVols;
        private volatile bool[] _pendingWsMutes;
        private volatile bool[] _pendingWsBaks;
        private volatile bool[] _pendingWsCons;
        private volatile bool _wsUpdateQueued;

        // Per-channel last-known bak/con toggle states for edge detection (false = initial)
        private bool[] _lastBak = new bool[5];
        private bool[] _lastCon = new bool[5];
        // Tracks the encoder position at the last scroll event (separate from _lastWsVols
        // so scroll direction is correct even while _lastWsVols is frozen at snapshot)
        private int[] _pickerScrollRef = new int[5];

        // Hardware encoder picker state (null = picker closed)
        private ChannelPickerState? _activePicker;
        private ChannelPickerOverlay? _pickerOverlay;
        // Channel index whose picker was closed during the current dispatcher tick; -1 = none.
        // Prevents the end-of-tick baseline update from overwriting ClosePickerWindow's snapshot restore.
        private int _pickerClosedThisTick = -1;

        private readonly AppSettingsManager _settingsManager;

        private readonly ISystemIntegrationService _systemIntegrationService;

        private readonly HashSet<string> _tempStringSet = new(StringComparer.OrdinalIgnoreCase);

        // Cached collections to avoid repeated allocations
        private readonly List<AudioTarget> _tempTargetList = new();

        private readonly TimerCoordinator _timerCoordinator;

        private readonly object _unmappedLock = new object();

        private readonly TimeSpan UNMAPPED_THROTTLE_INTERVAL = TimeSpan.FromMilliseconds(100);

        // 500ms calibration period
        private bool _allowVolumeApplication = false;

        private MMDevice _audioDevice;

        private AudioService _audioService;

        private ButtonActionHandler _buttonActionHandler;

        private ButtonGestureController _buttonGestures;

        private ObservableCollection<ButtonIndicatorViewModel> _buttonIndicators = new();

        private MMDevice _cachedAudioDevice;

        private SessionCollection _cachedSessionsForMeters;

        private bool _disableSmoothing = false;

        private int _expectedSliderCount = -1;

        // A single disagreeing field count must not rebuild the panel; see SliderCountStabilizer.
        private readonly SliderCountStabilizer _sliderCountStabilizer = new SliderCountStabilizer(0);

        private float _exponentialVolumeFactor = 2f;

        private bool _hasLoadedInitialSettings = false;

        private bool _hasSyncedMuteStates = false;

        private bool _isClosing = false;

        private bool _isExiting = false;

        private bool _isInitializing = true;

        // Track if we're actually exiting vs minimizing
        private DateTime _lastDeviceCacheTime = DateTime.MinValue;

        private DateTime _lastForcedCleanup = DateTime.MinValue;

        private DateTime _lastMeterSessionRefresh = DateTime.MinValue;

        private DateTime _lastUnmappedMeterUpdate = DateTime.MinValue;

        private bool _metersEnabled = true;

        // Track toggle state for latching buttons (PlayPause)
        private bool _playPauseState = false;

        private Dictionary<string, IAudioSessionEventsHandler> _registeredHandlers = new();
        private readonly Dictionary<string, AudioSessionControl> _registeredHandlerSessions = new();

        // Newest serial slider frame not yet applied; see SliderFrameCoalescer.
        private readonly SliderFrameCoalescer _sliderFrames = new();

        private int _sessionCacheHitCount = 0;

        private List<(AudioSessionControl session, string sessionId, string instanceId)> _sessionIdCache = new();

        private AudioEndpointVolume _systemVolume;

        private bool _useExponentialVolume = false;

        private bool isDarkTheme = false;

        #endregion Private Fields

        #region Public Constructors

        // false = paused/stopped, true = playing
        public MainWindow()
        {
            _isInitializing = true;
            // Use default render mode (hardware accelerated when available) for smoother UI
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            InitializeComponent();
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;

            string iconPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Square150x150Logo.scale-200.ico");

            // Initialize managers
            _deviceManager = new DeviceCacheManager();
            _settingsManager = new AppSettingsManager();
            _profileManager = new ProfileManager(_settingsManager);
            _serialManager = new SerialConnectionManager();
            _wsManager = new WebSocketConnectionManager();
            _timerCoordinator = new TimerCoordinator();
            _overlayService = ServiceLocator.Get<IOverlayService>();
            _systemIntegrationService = ServiceLocator.Get<ISystemIntegrationService>();
            _powerManagementService = ServiceLocator.Get<IPowerManagementService>();

            // Wire up power management events
            _powerManagementService.SystemSuspending += OnSystemSuspending;
            _powerManagementService.SystemResuming += OnSystemResuming;
            _powerManagementService.SystemResumed += OnSystemResumed;

            _audioService = new AudioService();

            // Load profiles (includes migration if needed)
            _profileManager.LoadProfiles();

            // Load settings from active profile but don't auto-connect to serial port yet
            LoadSettingsWithoutSerialConnection();

            // Initialize profile UI
            LoadProfilesIntoUI();

            // Load the saved port name from settings BEFORE populating ports
            LoadSavedPortName();

            // Load ports AFTER loading the saved port name so ComboBox can select the correct port
            LoadAvailablePorts();

            _audioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _systemVolume = _audioDevice.AudioEndpointVolume;
            _systemVolume.OnVolumeNotification += AudioEndpointVolume_OnVolumeNotification;

            _audioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            // Initialize timers
            _timerCoordinator.InitializeTimers();
            _timerCoordinator.MeterUpdate += UpdateMeters;
            _timerCoordinator.SessionCacheUpdate += SessionCacheTimer_Tick;
            _timerCoordinator.ForceCleanup += ForceCleanupTimer_Tick;
            _timerCoordinator.SerialReconnectAttempt += SerialReconnectTimer_Tick;
            _timerCoordinator.SerialWatchdogCheck += SerialWatchdogTimer_Tick;
            _timerCoordinator.PositionSave += PositionSaveTimer_Tick;
            _timerCoordinator.WsReconnectAttempt += WsReconnectTimer_Tick;
            _timerCoordinator.WsVolumeSync += WsVolumeSyncTimer_Tick;

            // Setup serial manager events
            _serialManager.DataReceived += HandleSliderData;
            _serialManager.ButtonStateChanged += HandleButtonPress;
            _serialManager.Connected += () =>
            {
                // Normal priority, queued before any button event of the new connection
                Dispatcher.BeginInvoke(ResetButtonGestures);
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateConnectionStatus();

                    // Update ComboBox to show the connected port
                    if (!string.IsNullOrEmpty(_serialManager.CurrentPort))
                    {
                        ComPortSelector.SelectedItem = _serialManager.CurrentPort;
                    }

                    // Stop reconnection timer on successful connection
                    _timerCoordinator.StopSerialReconnect();
                }, DispatcherPriority.Background); // FIX: Use background priority to prevent focus stealing
            };
            _serialManager.Disconnected += () =>
            {
                _allowVolumeApplication = false;
                Dispatcher.BeginInvoke(ResetButtonGestures);
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateConnectionStatus();

                    // Start reconnection timer only if not manually disconnected
                    if (_serialManager.ShouldAttemptReconnect())
                    {
                        _timerCoordinator.StartSerialReconnect();
                    }
                }, DispatcherPriority.Background); // FIX: Use background priority to prevent focus stealing
            };
            _serialManager.ProtocolValidated += (validatedPort) =>
            {
                Dispatcher.BeginInvoke(() =>
                {

                    // Only save the port name once protocol is validated
                    _settingsManager.AppSettings.PortName = validatedPort;
                    SaveSettings();

                    UpdateConnectionStatus();
                }, DispatcherPriority.Background);
            };

            // Setup WebSocket manager events
            _wsManager.Connected += () =>
            {
                Dispatcher.BeginInvoke(async () =>
                {
                    _timerCoordinator.StopWsReconnect();
                    UpdateConnectionStatus();
                    await SendWebSocketInitialStateAsync();
                    _timerCoordinator.StartWsVolumeSync();
                }, DispatcherPriority.Background);
            };
            _wsManager.Disconnected += () =>
            {
                _allowVolumeApplication = false;
                _timerCoordinator.StopWsVolumeSync();
                Dispatcher.BeginInvoke(() =>
                {
                    // Close any open picker — device is gone
                    ClosePickerWindow();
                });
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateConnectionStatus();
                    if (_wsManager.ShouldAttemptReconnect)
                        _timerCoordinator.StartWsReconnect();
                }, DispatcherPriority.Background);
            };
            _wsManager.UpdateReceived += (vols, mutes, baks, cons) => HandleWebSocketUpdate(vols, mutes, baks, cons);

            StartSessionCacheUpdater();

            // Start serial watchdog only in serial mode
            if (_settingsManager.AppSettings.ConnectionMode != ConnectionMode.WebSocket)
                _timerCoordinator.StartSerialWatchdog();

            MyNotifyIcon.Icon = new System.Drawing.Icon(iconPath);
            CreateNotifyIconContextMenu();
            IconHandler.AddIconToRemovePrograms("DeejNG");
            _systemIntegrationService.SetDisplayIcon();

            // CRITICAL: Initialize overlay and subscribe to events BEFORE potentially hiding the window
            // This ensures the subscription happens even when starting minimized


            _overlayService.Initialize();

            // Subscribe to PositionChanged event
            _overlayService.PositionChanged += OnOverlayPositionChanged;


            // Update overlay with settings
            _overlayService.UpdateSettings(_settingsManager.AppSettings);

            _isInitializing = false;
            if (_settingsManager.AppSettings.StartMinimized)
            {
                WindowState = WindowState.Minimized;
                Hide();
                MyNotifyIcon.Visibility = Visibility.Visible;
            }

            _timerCoordinator.StartForceCleanup();

            // Setup device connection based on configured mode
            if (_settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket)
                SetupAutomaticWebSocketConnection();
            else
                SetupAutomaticSerialConnection();

            // Initialize theme selector
            InitializeThemeSelector();

            // Set version text from ClickOnce manifest or assembly
            VersionText.Text = GetApplicationVersion();
        }

        #endregion Public Constructors

        #region Public Methods

        /// <summary>
        /// Finds the ChannelControl that currently controls the specified target
        /// </summary>
        /// <param name="targetName">The target application name</param>
        /// <returns>The control managing this target, or null if not found</returns>
        public ChannelControl FindControlForTarget(string targetName)
        {
            if (string.IsNullOrWhiteSpace(targetName)) return null;

            string normalizedTarget = targetName.ToLowerInvariant();

            foreach (var control in _channelControls)
            {
                foreach (var target in control.AudioTargets)
                {
                    if (!target.IsInputDevice &&
                        string.Equals(target.Name, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        return control;
                    }
                }
            }

            return null;
        }

        public HashSet<string> GetAllMappedApplications()
        {
            // Reuse the temp set instead of creating new ones
            _tempStringSet.Clear();

            foreach (var control in _channelControls)
            {
                foreach (var target in control.AudioTargets)
                {
                    if (!target.IsInputDevice && !string.IsNullOrEmpty(target.Name))
                    {
                        _tempStringSet.Add(target.Name.ToLowerInvariant());
                    }
                }
            }

            // Apps controlled by a held layer are mapped too, otherwise Unmapped would fight the layer
            if (_buttonGestures != null)
            {
                foreach (var target in _buttonGestures.GetActiveLayerTargets())
                {
                    if (!target.IsInputDevice && !string.IsNullOrEmpty(target.Name))
                    {
                        _tempStringSet.Add(target.Name.ToLowerInvariant());
                    }
                }
            }

            // Return a copy to avoid modification issues
            return new HashSet<string>(_tempStringSet, StringComparer.OrdinalIgnoreCase);
        }

        public string GetChannelLabel(ChannelControl control)
        {
            if (control.AudioTargets != null && control.AudioTargets.Count > 0)
            {
                var primaryTarget = control.AudioTargets.FirstOrDefault();
                if (primaryTarget != null && !string.IsNullOrEmpty(primaryTarget.Name))
                {
                    string name = primaryTarget.Name;

                    // Handle special cases
                    if (name.Equals("system", StringComparison.OrdinalIgnoreCase))
                        return "System";
                    if (name.Equals("unmapped", StringComparison.OrdinalIgnoreCase))
                        return "Unmapped";
                    if (name.Equals("current", StringComparison.OrdinalIgnoreCase))
                    {
                        var label = "Current";
                        var focusTarget = AudioUtilities.GetCurrentFocusTarget();
                        if (focusTarget != "")
                        {
                            label += $" ({char.ToUpper(focusTarget[0]) + focusTarget[1..].ToLower()})";
                        }

                        return label;
                    }

                    // For regular app names, return the full name (wrapping will handle display)
                    return char.ToUpper(name[0]) + name.Substring(1).ToLower();
                }
            }

            // Fallback to channel number
            int channelIndex = _channelControls.IndexOf(control);
            return $"Channel {channelIndex + 1}";
        }

        public AppSettings GetCurrentSettings()
        {
            return _settingsManager?.AppSettings ?? new AppSettings();
        }

        public List<string> GetCurrentTargets()
        {
            return _channelControls
                .Select(c => c.TargetExecutable?.Trim().ToLowerInvariant())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Handles session disconnection events from the decoupled handlers
        /// </summary>
        /// <param name="targetName">The target that disconnected</param>
        public void HandleSessionDisconnected(string targetName)
        {
            try
            {
                // The session is gone, so only drop our references
                RemoveSessionHandler(targetName, unregister: false);
            }
            catch (Exception ex)
            {

            }
        }

        public void SaveOverlayPosition(double x, double y)
        {


            // Update settings with position AND screen information
            if (_settingsManager.AppSettings != null)
            {
                _settingsManager.AppSettings.OverlayX = x;
                _settingsManager.AppSettings.OverlayY = y;

                // Save screen information for multi-monitor support
                var screenInfo = DeejNG.Core.Helpers.ScreenPositionManager.GetScreenInfo(x, y);
                _settingsManager.AppSettings.OverlayScreenDevice = screenInfo.DeviceName;
                _settingsManager.AppSettings.OverlayScreenBounds = screenInfo.Bounds;



                // Save directly to settings.json - no debouncing needed since this only fires on mouse release
                _settingsManager.SaveSettings(_settingsManager.AppSettings);


            }
        }

        public void ShowVolumeOverlay()
        {
            if (_settingsManager.AppSettings?.OverlayEnabled == true)
            {
                var volumes = _channelControls.Select(c => c.CurrentVolume).ToList();
                var labels = _channelControls.Select(c => GetChannelLabel(c)).ToList();
                _overlayService.ShowOverlay(volumes, labels);
            }
        }

        /// <summary>
        /// Updates COM port and automatically switches connection if needed.
        /// </summary>
        public void UpdateComPort(string newPort, int baudRate)
        {
            if (string.IsNullOrEmpty(newPort)) return;


            // Update settings immediately
            _settingsManager.AppSettings.PortName = newPort;
            _settingsManager.AppSettings.BaudRate = baudRate;
            SaveSettings();

            // Update UI selector immediately (before async operations)
            ComPortSelector.SelectedItem = newPort;

            // If connected to a different port, switch
            if (_serialManager.IsConnected &&
                !string.Equals(_serialManager.CurrentPort, newPort, StringComparison.OrdinalIgnoreCase))
            {


                // Stop reconnection timer
                _timerCoordinator.StopSerialReconnect();

                // Disconnect from old port
                _serialManager.ManualDisconnect();

                // Wait for clean disconnect, then reconnect
                var reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                EventHandler reconnectHandler = null;
                reconnectHandler = (s, args) =>
                {
                    reconnectTimer.Tick -= reconnectHandler;
                    reconnectTimer.Stop();


                    _serialManager.InitSerial(newPort, baudRate);
                };
                reconnectTimer.Tick += reconnectHandler;
                reconnectTimer.Start();
            }
            // If not connected and in serial mode, auto-connect if user selected a port
            else if (!_serialManager.IsConnected && !_isInitializing &&
                     _settingsManager.AppSettings.ConnectionMode != ConnectionMode.WebSocket)
            {

                _serialManager.InitSerial(newPort, baudRate);
            }
        }

        public void UpdateOverlayPosition(double x, double y)
        {
            _overlayService.UpdatePosition(x, y);
        }

        public void UpdateOverlaySettings(AppSettings newSettings)
        {
            _overlayService.UpdateSettings(newSettings);

            // Update the settings manager with the new settings
            _settingsManager.AppSettings.OverlayEnabled = newSettings.OverlayEnabled;
            _settingsManager.AppSettings.OverlayOpacity = newSettings.OverlayOpacity;
            _settingsManager.AppSettings.OverlayTimeoutSeconds = newSettings.OverlayTimeoutSeconds;
            _settingsManager.AppSettings.OverlayTextColor = newSettings.OverlayTextColor;
            _settingsManager.AppSettings.OverlayX = newSettings.OverlayX;
            _settingsManager.AppSettings.OverlayY = newSettings.OverlayY;
            _settingsManager.AppSettings.OverlayScreenDevice = newSettings.OverlayScreenDevice;
            _settingsManager.AppSettings.OverlayScreenBounds = newSettings.OverlayScreenBounds;

            // Update button configuration
            _settingsManager.AppSettings.NumberOfButtons = newSettings.NumberOfButtons;
            _settingsManager.AppSettings.ButtonMappings = newSettings.ButtonMappings;
            _settingsManager.AppSettings.LongPressThresholdMs = newSettings.LongPressThresholdMs;
            _settingsManager.AppSettings.DoublePressWindowMs = newSettings.DoublePressWindowMs;

            // BUGFIX: Update baud rate from SettingsWindow
            // This ensures baud rate changes from the UI are persisted
            _settingsManager.AppSettings.BaudRate = newSettings.BaudRate;

            // Update excluded apps list for unmapped applications feature
            _settingsManager.AppSettings.ExcludedFromUnmapped = newSettings.ExcludedFromUnmapped ?? new List<string>();

            // Handle connection mode changes (Serial ↔ WebSocket)
            bool modeChanged = _settingsManager.AppSettings.ConnectionMode != newSettings.ConnectionMode;
            _settingsManager.AppSettings.ConnectionMode = newSettings.ConnectionMode;
            _settingsManager.AppSettings.WebSocketHost = newSettings.WebSocketHost;
            _settingsManager.AppSettings.WebSocketPort = newSettings.WebSocketPort;

            // Update OledDeej device config settings
            _settingsManager.AppSettings.OledScreensaverTimeoutSeconds = newSettings.OledScreensaverTimeoutSeconds;
            _settingsManager.AppSettings.OledEncoderSensitivity = newSettings.OledEncoderSensitivity;

            // Re-send config to device immediately so new sensitivity/screensaver takes effect without restart
            if (_settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket && _wsManager.IsConnected)
            {
                SendWebSocketChannelNames();
            }

            if (modeChanged)
            {
                _serialManager.ManualDisconnect();
                _wsManager.ManualDisconnect();
                _timerCoordinator.StopSerialReconnect();
                _timerCoordinator.StopWsReconnect();
                _allowVolumeApplication = false;

                if (newSettings.ConnectionMode == ConnectionMode.WebSocket)
                {
                    _timerCoordinator.StopSerialWatchdog();
                    SetupAutomaticWebSocketConnection();
                }
                else
                {
                    _timerCoordinator.StartSerialWatchdog();
                    SetupAutomaticSerialConnection();
                }
            }

            // Reconfigure button layout if button count changed
            ConfigureButtonLayout();

            // CRITICAL FIX: Save to profile after updating overlay settings
            SaveSettings();
        }

        #endregion Public Methods

        #region Protected Methods

        protected override void OnClosed(EventArgs e)
        {
            _isClosing = true;

            // Force save settings (including overlay position) before shutdown
            // CRITICAL FIX: Save to profile, not legacy settings file
            if (_settingsManager?.AppSettings != null && _profileManager != null)
            {
                try
                {
                    // Update the active profile with current settings and save
                    _profileManager.UpdateActiveProfileSettings(_settingsManager.AppSettings);
                    _profileManager.SaveProfiles();

                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[OnClosed] Failed to save profile: {ex}");
                }
            }

            // Stop all timers first
            _timerCoordinator.StopAll();

            // Unsubscribe from power management events
            if (_powerManagementService != null)
            {
                _powerManagementService.SystemSuspending -= OnSystemSuspending;
                _powerManagementService.SystemResuming -= OnSystemResuming;
                _powerManagementService.SystemResumed -= OnSystemResumed;
            }

            // Dispose services
            _overlayService?.Dispose();
            _powerManagementService?.Dispose();

            // Clean up all registered event handlers
            foreach (var target in _registeredHandlers.Keys.ToList())
            {
                try
                {
                    RemoveSessionHandler(target, unregister: true);
                }
                catch (Exception ex)
                {

                }
            }

            // Dispose managers
            _serialManager?.Dispose();
            _wsManager?.Dispose();
            _deviceManager?.Dispose();
            _timerCoordinator?.Dispose();

            // Unsubscribe from all events
            try
            {
                if (_systemVolume != null)
                {
                    _systemVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification;
                }
            }
            catch { }

            // Clean up all COM objects
            foreach (var sessionTuple in _sessionIdCache)
            {
                try
                {
                    if (sessionTuple.session != null)
                    {
                        int refCount = Marshal.FinalReleaseComObject(sessionTuple.session);

                    }
                }
                catch { }
            }
            _sessionIdCache.Clear();

            // Force final garbage collection
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            base.OnClosed(e);
        }

        protected override void OnStateChanged(EventArgs e)
        {
            if (WindowState == WindowState.Minimized)
            {
                // Only hide the window and show the NotifyIcon when minimized
                this.Hide();
                MyNotifyIcon.Visibility = Visibility.Visible;
            }
            else
            {
                // Ensure the NotifyIcon is hidden when the window is not minimized
                MyNotifyIcon.Visibility = Visibility.Collapsed;
            }

            base.OnStateChanged(e);
        }

        #endregion Protected Methods

        #region Private Methods

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        private void ApplyTheme(string theme)
        {
            try
            {
                isDarkTheme = theme == "Dark";
                Uri themeUri;
                if (theme == "Dark")
                {
                    themeUri = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Dark.xaml");
                    isDarkTheme = true;
                }
                else
                {
                    themeUri = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Light.xaml");
                    isDarkTheme = false;
                }

                // Update the theme
                var existingTheme = Application.Current.Resources.MergedDictionaries.FirstOrDefault(d => d.Source == themeUri);
                if (existingTheme == null)
                {
                    existingTheme = new ResourceDictionary() { Source = themeUri };
                    Application.Current.Resources.MergedDictionaries.Add(existingTheme);
                }

                // Remove the other theme
                var otherThemeUri = isDarkTheme
                    ? new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Light.xaml")
                    : new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Dark.xaml");

                var currentTheme = Application.Current.Resources.MergedDictionaries.FirstOrDefault(d => d.Source == otherThemeUri);
                if (currentTheme != null)
                {
                    Application.Current.Resources.MergedDictionaries.Remove(currentTheme);
                }
            }
            catch (Exception ex)
            {

            }
        }

        // Slider moves: an app muted on its own in Windows keeps its own mute state
        private void ApplyVolumeToTargets(ChannelControl ctrl, List<AudioTarget> targets, float level) =>
            ApplyVolumeToTargets(targets, level, ctrl.MuteForSliderMove);

        /// <param name="isMuted">Mute state to apply; null keeps each target's current mute state.</param>
        private void ApplyVolumeToTargets(ChannelControl ctrl, List<AudioTarget> targets, float level, bool? isMuted) =>
            ApplyVolumeToTargets(targets, level, _ => isMuted);

        private void ApplyVolumeToTargets(List<AudioTarget> targets, float level, Func<AudioTarget, bool?> muteFor)
        {
            if (!_allowVolumeApplication) return;

            foreach (var target in targets)
            {
                bool? isMuted = muteFor(target);
                try
                {
                    if (target.IsInputDevice)
                    {
                        _deviceManager.ApplyInputDeviceVolume(target.Name, level, isMuted);
                    }
                    else if (target.IsOutputDevice)
                    {
                        _deviceManager.ApplyOutputDeviceVolume(target.Name, level, isMuted);
                    }
                    else if (string.Equals(target.Name, "unmapped", StringComparison.OrdinalIgnoreCase))
                    {
                        lock (_unmappedLock)
                        {
                            var now = DateTime.Now;
                            if ((now - _lastUnmappedMeterUpdate) < UNMAPPED_THROTTLE_INTERVAL)
                            {
                                // Skip for responsiveness
                            }
                            _lastUnmappedMeterUpdate = now;

                            var mappedApps = GetAllMappedApplications();
                            mappedApps.Remove("unmapped");
                            if (mappedApps.Remove("current"))
                            {
                                var focusTarget = AudioUtilities.GetCurrentFocusTarget();
                                if (focusTarget != "")
                                {
                                    mappedApps.Add(focusTarget);
                                }
                            }
                            var excludedApps = _settingsManager.AppSettings?.ExcludedFromUnmapped;
                            _audioService.ApplyVolumeToUnmappedApplications(level, isMuted, mappedApps, excludedApps);
                        }
                    }
                    else if (string.Equals(target.Name, "current", StringComparison.OrdinalIgnoreCase))
                    {
                        _audioService.ApplyVolumeToCurrent(level, isMuted);
                    }
                    else
                    {
                        _audioService.ApplyVolumeToTarget(target.Name, level, isMuted);
                    }
                }
                catch (Exception ex)
                {

                }
            }
        }

        /// <summary>
        /// Persists the last-known volume and mute state for every named-app target on
        /// the given channel.  Called whenever an encoder change or UI slider change is
        /// applied so that the values survive an app restart.
        /// </summary>
        private void PersistLastKnownVolume(ChannelControl ctrl, float level)
        {
            if (ctrl.AudioTargets == null) return;
            var lkv = _settingsManager.AppSettings.LastKnownVolumes ??= new Dictionary<string, int>();
            var lkm = _settingsManager.AppSettings.LastKnownMutes ??= new Dictionary<string, bool>();

            int volInt = (int)Math.Round(Math.Clamp(level, 0f, 1f) * 100f);

            foreach (var target in ctrl.AudioTargets)
            {
                if (string.IsNullOrWhiteSpace(target.Name)) continue;
                if (target.IsInputDevice || target.IsOutputDevice) continue;
                string name = target.Name.ToLowerInvariant();
                if (name == "system" || name == "unmapped" || name == "current") continue;

                lkv[name] = volInt;
                lkm[name] = ctrl.IsTargetMuted(target);
            }
        }

        /// <summary>
        /// Saves all current channel volumes to the persisted last-known-volumes store
        /// and writes to disk.  Throttled — call freely.
        /// </summary>
        private void FlushLastKnownVolumes()
        {
            foreach (var ctrl in _channelControls)
            {
                PersistLastKnownVolume(ctrl, ctrl.CurrentVolume);
            }
            // Persist to disk via the normal settings save path
            _settingsManager.SaveSettings(_settingsManager.AppSettings);
        }

        private void AudioEndpointVolume_OnVolumeNotification(AudioVolumeNotificationData data)
        {
            Dispatcher.Invoke(() =>
            {
                FindControlForTarget("system")?.ApplyExternalMute("system", data.Muted);
            });
        }

        private void AutoSizeToChannels()
        {
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var work = SystemParameters.WorkArea;

                    // Measure desired size of the channel area (independent of current window size)
                    SliderPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Size desiredChannels = SliderPanel.DesiredSize;

                    // Compute target width based on desired channel width
                    double width = Math.Min(Math.Max(desiredChannels.Width + 60, 900), work.Width - 40);
                    if (Math.Abs(this.Width - width) > 2)
                        this.Width = width;

                    // Compute target height using measured channel height + chrome rows
                    double titleH = TitleBarGrid?.ActualHeight > 0 ? TitleBarGrid.ActualHeight : 48;
                    // Toolbar height is auto-calculated (profile/settings row)
                    double toolbarH = 44; // Approximate toolbar height
                    double statusH = StatusBar?.ActualHeight ?? 0;
                    double contentH = Math.Max(desiredChannels.Height + 40, 320); // pad, minimum
                    double desired = titleH + toolbarH + contentH + statusH + 60; // overall padding
                    double height = Math.Min(desired, work.Height - 20);
                    if (Math.Abs(this.Height - height) > 2)
                        this.Height = height;
                }, DispatcherPriority.Render);
            }
            catch { }
        }

        /// <summary>
        /// Handles UI button indicator clicks to execute button actions.
        /// </summary>
        private void ButtonIndicator_Click(object sender, MouseButtonEventArgs e)
        {
            try
            {
                if (sender is Border border && border.DataContext is ButtonIndicatorViewModel viewModel)
                {
                    var settings = _settingsManager.AppSettings;
                    if (settings == null || settings.ButtonMappings == null) return;

                    // Find the mapping for this button
                    var mapping = settings.ButtonMappings.FirstOrDefault(m => m.ButtonIndex == viewModel.ButtonIndex);
                    if (mapping == null || mapping.Action == ButtonAction.None) return;

                    EnsureButtonHandlers();

                    // For non-latched buttons, briefly show pressed state
                    if (!IsLatchedIndicator(mapping))
                    {
                        viewModel.IsPressed = true;

                        // Reset after a brief delay
                        Task.Delay(150).ContinueWith(_ =>
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                viewModel.IsPressed = false;
                            });
                        });
                    }

                    // Clicking the indicator always runs the short-press action
                    ExecuteButtonBinding(mapping, mapping);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Button] Indicator click failed: {ex.Message}");
            }
        }

        private void CleanupEventHandlers()
        {
            try
            {
                // Compare against every target, as SyncMuteStates registers them, not just each
                // channel's first one: unregistering a secondary app's handler stops its mute sync.
                var mapped = SessionHandlerCleanup.MappedApplications(_channelControls.Select(c => c.AudioTargets));
                var handlersToRemove = SessionHandlerCleanup.SelectStale(_registeredHandlers.Keys, mapped);

                foreach (var target in handlersToRemove)
                {
                    RemoveSessionHandler(target, unregister: true);
                }
            }
            catch (Exception ex)
            {

            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void ComPortSelector_DropDownOpened(object sender, EventArgs e)
        {

            LoadAvailablePorts();
        }

        private void ComPortSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ComPortSelector.SelectedItem is string selectedPort)
            {
                _serialManager.SetUserSelectedPort(selectedPort);

                // Save the port immediately when user manually selects it
                // This ensures the selection persists across reboots even if connection fails
                if (!_isInitializing && _hasLoadedInitialSettings)
                {

                    _settingsManager.AppSettings.PortName = selectedPort;
                    SaveSettings();
                }

                // AUTO-CONNECT: Handle port switching (even during initialization)
                // Skip only if we're in the very first load and no user interaction
                // Never attempt serial connection in WebSocket mode
                if (_hasLoadedInitialSettings &&
                    _settingsManager.AppSettings.ConnectionMode != ConnectionMode.WebSocket)
                {
                    bool isCurrentlyConnected = _serialManager.IsConnected;
                    string currentPort = _serialManager.CurrentPort;

                    // If connected to a different port, disconnect and reconnect
                    if (isCurrentlyConnected && !string.IsNullOrEmpty(currentPort) &&
                        !string.Equals(currentPort, selectedPort, StringComparison.OrdinalIgnoreCase))
                    {

                        // Stop reconnection timer
                        _timerCoordinator.StopSerialReconnect();

                        // Disconnect from old port
                        _serialManager.ManualDisconnect();

                        // Use a short delay to ensure clean disconnect before reconnecting
                        var reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                        EventHandler reconnectHandler = null;
                        reconnectHandler = (s, args) =>
                        {
                            reconnectTimer.Tick -= reconnectHandler;
                            reconnectTimer.Stop();

                            // Connect to new port with saved baud rate
                            int baud = _settingsManager.AppSettings.BaudRate > 0
                                ? _settingsManager.AppSettings.BaudRate
                                : 9600;


                            _serialManager.InitSerial(selectedPort, baud);
                        };
                        reconnectTimer.Tick += reconnectHandler;
                        reconnectTimer.Start();
                    }
                    // If not connected at all, auto-connect
                    else if (!isCurrentlyConnected && !_isInitializing)
                    {

                        int baud = _settingsManager.AppSettings.BaudRate > 0
                            ? _settingsManager.AppSettings.BaudRate
                            : 9600;

                        _serialManager.InitSerial(selectedPort, baud);
                    }
                }
            }
        }

        /// <summary>
        /// Configures button indicators UI. Buttons are now auto-detected from serial data.
        /// </summary>
        private void ConfigureButtonLayout()
        {
            try
            {
                // Buttons are now auto-detected from serial protocol (10000/10001 values)
                // No need to configure serial manager - it auto-detects

                EnsureButtonHandlers();
                _buttonGestures.Reset();

                // Update button indicators UI
                UpdateButtonIndicators();


            }
            catch (Exception ex)
            {

            }
        }

        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket)
            {
                // In WebSocket mode the main Connect button toggles the WS connection
                if (_wsManager.IsConnected)
                {
                    _timerCoordinator.StopWsReconnect();
                    _wsManager.ManualDisconnect();
                    UpdateConnectionStatus();
                }
                else
                {
                    var settings = _settingsManager.AppSettings;
                    TriggerWebSocketConnect(settings.WebSocketHost, settings.WebSocketPort);
                }
            }
            else
            {
                // Serial mode
                if (_serialManager.IsConnected)
                {
                    // User wants to disconnect manually
                    _timerCoordinator.StopSerialReconnect();
                    _serialManager.ManualDisconnect();
                }
                else
                {
                    // User wants to connect to selected port
                    if (ComPortSelector.SelectedItem is string selectedPort)
                    {
                        // Use the last saved baud rate if available, otherwise default to 9600
                        int baud = _settingsManager.AppSettings.BaudRate > 0
                            ? _settingsManager.AppSettings.BaudRate
                            : 9600;

                        // Update button state immediately
                        ConnectButton.IsEnabled = false;
                        ConnectButton.Content = "Connecting...";

                        // Stop automatic reconnection while user is manually connecting
                        _timerCoordinator.StopSerialReconnect();

                        // Disconnect WebSocket if somehow still open
                        if (_wsManager.IsConnected)
                            _wsManager.ManualDisconnect();

                        // Try connection
                        _serialManager.InitSerial(selectedPort, baud);

                        // Reset button after short delay
                        var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                        resetTimer.Tick += (s, args) =>
                        {
                            resetTimer.Stop();
                            UpdateConnectionStatus();
                        };
                        resetTimer.Start();
                    }
                    else
                    {
                        MessageBox.Show("Please select a COM port first.", "No Port Selected",
                                      MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
            }
        }

        private void CreateNotifyIconContextMenu()
        {
            try
            {
                ContextMenu contextMenu = new ContextMenu();

                // Show/Hide Window
                MenuItem showHideMenuItem = new MenuItem();
                showHideMenuItem.Header = "Show/Hide";
                showHideMenuItem.Click += ShowHideMenuItem_Click;

                // Exit
                MenuItem exitMenuItem = new MenuItem();
                exitMenuItem.Header = "Exit";
                exitMenuItem.Click += ExitMenuItem_Click;

                contextMenu.Items.Add(showHideMenuItem);
                contextMenu.Items.Add(new Separator());
                contextMenu.Items.Add(exitMenuItem);

                MyNotifyIcon.ContextMenu = contextMenu;
            }
            catch (Exception ex)
            {

            }
        }

        /// <summary>
        /// Deletes the current profile
        /// </summary>
        private void DeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string currentName = _profileManager.ActiveProfile.Name;

                // Prevent deletion of last profile
                if (_profileManager.ProfileCollection.Profiles.Count <= 1)
                {
                    ConfirmationDialog.ShowOK("Cannot Delete",
                        "Cannot delete the last profile. At least one profile must exist.", this);
                    return;
                }

                var result = ConfirmationDialog.ShowYesNo("Confirm Delete",
                    $"Are you sure you want to delete profile '{currentName}'?\n\n" +
                    "This action cannot be undone.", this);

                if (result == ConfirmationDialog.ButtonResult.Yes)
                {
                    if (_profileManager.DeleteProfile(currentName))
                    {
                        LoadProfilesIntoUI();

                        // Load the new active profile
                        LoadSettingsWithoutSerialConnection();

                        ConfirmationDialog.ShowOK("Success",
                            $"Profile '{currentName}' deleted successfully.", this);
                    }
                    else
                    {
                        ConfirmationDialog.ShowOK("Error",
                            $"Failed to delete profile '{currentName}'.", this);
                    }
                }
            }
            catch (Exception ex)
            {
                ConfirmationDialog.ShowOK("Error",
                    $"Error deleting profile: {ex.Message}", this);
            }
        }

        private void DisableSmoothingCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            _disableSmoothing = true;
            SaveSettings();
        }

        private void DisableSmoothingCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            _disableSmoothing = false;
            SaveSettings();
        }

        private async void ExitMenuItem_Click(object sender, RoutedEventArgs e)
        {
            _isExiting = true; // Set flag to allow actual exit
            Application.Current.Shutdown();
        }

        private void ExponentialVolumeFactorSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _exponentialVolumeFactor = (float)e.NewValue;
            SaveSettings();
        }

        private AudioSessionControl? FindSessionOptimized(SessionCollection sessions, string targetName)
        {
            try
            {
                int maxSessions = Math.Min(sessions.Count, 20);

                // Normalize target name for fuzzy matching
                string cleanedTargetName = Path.GetFileNameWithoutExtension(targetName).ToLowerInvariant();

                for (int i = 0; i < maxSessions; i++)
                {
                    try
                    {
                        var session = sessions[i];
                        if (session == null) continue;

                        int pid = (int)session.GetProcessID;
                        if (pid <= 4) continue;

                        string processName = AudioUtilities.GetProcessNameSafely(pid);
                        if (string.IsNullOrEmpty(processName)) continue;

                        // Normalize process name for fuzzy matching
                        string cleanedProcessName = Path.GetFileNameWithoutExtension(processName).ToLowerInvariant();

                        // Use fuzzy matching: exact match OR contains
                        if (cleanedProcessName.Equals(cleanedTargetName, StringComparison.OrdinalIgnoreCase) ||
                            cleanedProcessName.Contains(cleanedTargetName, StringComparison.OrdinalIgnoreCase) ||
                            cleanedTargetName.Contains(cleanedProcessName, StringComparison.OrdinalIgnoreCase))
                        {
                            return session;
                        }
                    }
                    catch (ArgumentException) { continue; }
                    catch { continue; }
                }
            }
            catch (Exception ex)
            {

            }

            return null;
        }

        private void ForceCleanupTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing) return;

            try
            {

                _audioService?.ForceCleanup();
                AudioUtilities.ForceCleanup();

                CleanupEventHandlers();

                // Refresh device cache if needed
                if (_deviceManager.ShouldRefreshCache())
                {
                    _deviceManager.RefreshCaches();
                }

                // Force COM object cleanup
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                _lastForcedCleanup = DateTime.Now;

            }
            catch (Exception ex)
            {

            }
        }

        private void GenerateSliders(int count)
        {
            SliderPanel.Children.Clear();
            _channelControls.Clear();

            // CRITICAL FIX: Load from active profile, not from disk
            var savedSettings = _profileManager.GetActiveProfileSettings();
            var savedTargetGroups = savedSettings?.SliderTargets ?? new List<List<AudioTarget>>();

            Debug.WriteLine($"[GenerateSliders] Active profile: {_profileManager.ActiveProfile?.Name}");
            Debug.WriteLine($"[GenerateSliders] Slider count: {count}, Target groups count: {savedTargetGroups.Count}");
            for (int g = 0; g < savedTargetGroups.Count; g++)
            {
                var targets = savedTargetGroups[g];
                Debug.WriteLine($"[GenerateSliders] Group {g}: {string.Join(", ", targets.Select(t => t?.Name ?? "null"))}");
            }

            _isInitializing = true;
            _allowVolumeApplication = false;

            // Every layout change funnels through here, so this is where the stabilizer resets.
            _sliderCountStabilizer.Reset(count);



            for (int i = 0; i < count; i++)
            {
                var control = new ChannelControl();

                // Set targets for this control
                List<AudioTarget> targetsForThisControl;

                if (i < savedTargetGroups.Count && savedTargetGroups[i].Count > 0)
                {
                    targetsForThisControl = savedTargetGroups[i];
                }
                else
                {
                    targetsForThisControl = new List<AudioTarget>();

                    if (i == 0)
                    {
                        targetsForThisControl.Add(new AudioTarget
                        {
                            Name = "system",
                            IsInputDevice = false
                        });
                    }
                }

                control.AudioTargets = targetsForThisControl;
                control.SetMuted(false, applyToAudio: false);

                control.TargetChanged += (_, _) =>
                {
                    SaveSettings();
                    SendWebSocketChannelNames();
                };

                control.VolumeOrMuteChanged += (targets, vol, mute) =>
                {
                    if (!_allowVolumeApplication) return;
                    // An explicit mute or unmute covers every target on the slider
                    ApplyVolumeToTargets(control, targets, vol, mute);
                    PersistLastKnownVolume(control, vol);

                    // Update button indicators when mute state changes via UI
                    UpdateMuteButtonIndicators();
                };

                control.SessionDisconnected += (sender, target) =>
                {
                    // The session is gone, so only drop our references
                    RemoveSessionHandler(target, unregister: false);
                };

                _channelControls.Add(control);
                SliderPanel.Children.Add(control);
            }

            SetMeterVisibilityForAll(ShowSlidersCheckBox.IsChecked ?? true);

            AutoSizeToChannels();



            // Configure button layout after sliders are generated
            ConfigureButtonLayout();
        }

        /// <summary>
        /// Gets the application version from ClickOnce manifest or assembly
        /// </summary>
        private string GetApplicationVersion()
        {
            try
            {
                // Try to read version from ClickOnce manifest file
                string manifestPath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DeejNG.exe.manifest");
                if (System.IO.File.Exists(manifestPath))
                {
                    var manifestXml = System.Xml.Linq.XDocument.Load(manifestPath);
                    var assemblyIdentity = manifestXml.Descendants().FirstOrDefault(x => x.Name.LocalName == "assemblyIdentity");
                    if (assemblyIdentity != null)
                    {
                        var versionAttr = assemblyIdentity.Attribute("version");
                        if (versionAttr != null)
                        {
                            return $"v{versionAttr.Value}";
                        }
                    }
                }
            }
            catch { }

            // Fallback to assembly version
            try
            {
                var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                return $"v{version?.Major}.{version?.Minor}.{version?.Build}.{version?.Revision}";
            }
            catch
            {
                return "v1.0.0";
            }
        }

        private string GetButtonActionIcon(ButtonAction action)
        {
            return action switch
            {
                ButtonAction.MediaPlayPause => "⏯",
                ButtonAction.MediaNext => "⏭",
                ButtonAction.MediaPrevious => "⏮",
                ButtonAction.MediaStop => "⏹",
                ButtonAction.MuteChannel => "🔇",
                ButtonAction.GlobalMute => "🔕",
                ButtonAction.ToggleInputOutput => "🔄",
                ButtonAction.SendKeys => "⌨",
                ButtonAction.RunCommand => "⚙",
                _ => "🔘"
            };
        }

        private string GetButtonActionText(ButtonMapping mapping)
        {
            if (mapping.IsAssigned)
                return GetBindingText(mapping);
            if (mapping.HasLongPress)
                return "Hold: " + GetBindingText(mapping.LongPress);
            if (mapping.HasDoublePress)
                return "2x: " + GetBindingText(mapping.DoublePress);
            if (mapping.HasHoldLayer)
                return "Layer";
            return "Not assigned";
        }

        private static string GetBindingText(ButtonActionBinding binding)
        {
            return binding.Action switch
            {
                ButtonAction.None => "Not assigned",
                ButtonAction.MediaPlayPause => "Play/Pause",
                ButtonAction.MediaNext => "Next Track",
                ButtonAction.MediaPrevious => "Previous Track",
                ButtonAction.MediaStop => "Stop",
                ButtonAction.MuteChannel => $"Mute Ch{binding.TargetChannelIndex + 1}",
                ButtonAction.GlobalMute => "Global Mute",
                ButtonAction.ToggleInputOutput => "Toggle I/O",
                ButtonAction.SendKeys => string.IsNullOrWhiteSpace(binding.KeyCombo) ? "Keys" : binding.KeyCombo,
                ButtonAction.RunCommand => "Run",
                _ => binding.Action.ToString()
            };
        }

        private string GetButtonActionTooltip(ButtonMapping mapping)
        {
            if (!mapping.HasAnything)
                return "No action assigned to this button";

            var lines = new List<string> { $"Button {mapping.ButtonIndex + 1}" };

            if (mapping.IsAssigned)
                lines.Add((mapping.HasLongPress || mapping.HasDoublePress || mapping.HasHoldLayer ? "Press: " : "") + GetBindingTooltip(mapping));
            if (mapping.HasDoublePress)
                lines.Add("Double press: " + GetBindingTooltip(mapping.DoublePress));
            if (mapping.HasLongPress)
                lines.Add("Hold: " + GetBindingTooltip(mapping.LongPress));
            if (mapping.HasHoldLayer)
            {
                foreach (var layer in mapping.HoldLayer.Where(l => l.Targets?.Count > 0))
                    lines.Add($"While held, Ch{layer.ChannelIndex + 1} → {string.Join(", ", layer.Targets.Select(t => t.Name))}");
            }

            return string.Join(Environment.NewLine, lines);
        }

        private static string GetBindingTooltip(ButtonActionBinding binding) =>
            binding.Action == ButtonAction.RunCommand ? $"Run: {binding.Command}" : GetBindingText(binding);

        private float GetUnmappedApplicationsPeakLevelOptimized(HashSet<string> mappedApplications, SessionCollection sessions)
        {
            float highestPeak = 0;

            try
            {
                int maxSessions = Math.Min(sessions.Count, 15);

                for (int i = 0; i < maxSessions; i++)
                {
                    try
                    {
                        var session = sessions[i];
                        if (session == null) continue;

                        int pid = (int)session.GetProcessID;
                        if (pid <= 4) continue;

                        string processName = AudioUtilities.GetProcessNameSafely(pid);

                        if (string.IsNullOrEmpty(processName) || mappedApplications.Contains(processName))
                        {
                            continue;
                        }

                        try
                        {
                            float peak = session.AudioMeterInformation.MasterPeakValue;
                            if (peak > 0.01f && peak > highestPeak)
                            {
                                highestPeak = peak;
                            }
                        }
                        catch { continue; }
                    }
                    catch { continue; }
                }
            }
            catch (Exception ex)
            {

            }

            return highestPeak;
        }

        /// <summary>
        /// Handles button press events from the serial manager.
        /// Gesture detection (short/long press, hold layers) is delegated to ButtonGestureController,
        /// which calls back into ExecuteButtonBinding.
        /// </summary>
        private void HandleButtonPress(int buttonIndex, bool isPressed)
        {
            try
            {
                var settings = _settingsManager.AppSettings;
                if (settings == null || settings.ButtonMappings == null) return;

                var mapping = settings.ButtonMappings.FirstOrDefault(m => m.ButtonIndex == buttonIndex);
                if (mapping == null) return;

                // Slider frames are coalesced, so take the one that arrived before this change and
                // apply it first; otherwise a hold layer could miss movement made while it was held.
                var sliderFrameBefore = _sliderFrames.TakeBeforeButton();

                // Single dispatcher call handles all UI updates and action execution
                Dispatcher.BeginInvoke(() =>
                {
                    if (sliderFrameBefore != null) ApplySliderFrame(sliderFrameBefore);

                    EnsureButtonHandlers();

                    // Non-latched indicators mirror the physical button state
                    var indicator = _buttonIndicators.FirstOrDefault(b => b.ButtonIndex == buttonIndex);
                    if (indicator != null && !IsLatchedIndicator(mapping) && indicator.IsPressed != isPressed)
                    {
                        indicator.IsPressed = isPressed;
                    }

                    _buttonGestures.OnButtonChanged(mapping, isPressed);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Button] HandleButtonPress failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Cancels held layers and pending gestures and clears pressed indicators,
        /// e.g. when the serial port disconnects or is reopened. Must be called on the UI thread.
        /// </summary>
        private void ResetButtonGestures()
        {
            _buttonGestures?.Reset();

            var mappings = _settingsManager.AppSettings?.ButtonMappings;
            foreach (var indicator in _buttonIndicators)
            {
                var mapping = mappings?.FirstOrDefault(m => m.ButtonIndex == indicator.ButtonIndex);
                if (mapping != null && !IsLatchedIndicator(mapping))
                    indicator.IsPressed = false;
            }
        }

        /// <summary>
        /// Creates the button action handler and gesture controller on first use.
        /// </summary>
        private void EnsureButtonHandlers()
        {
            _buttonActionHandler ??= new ButtonActionHandler(_channelControls);
            _buttonGestures ??= new ButtonGestureController(
                () => _settingsManager.AppSettings?.LongPressThresholdMs ?? 500,
                () => _settingsManager.AppSettings?.DoublePressWindowMs ?? 300,
                ExecuteButtonBinding);
        }

        /// <summary>
        /// Latched indicators show a state (mute / play) instead of the physical press.
        /// Buttons with a hold layer always show the physical press so the active layer is visible.
        /// </summary>
        private static bool IsLatchedIndicator(ButtonMapping mapping) =>
            !mapping.HasHoldLayer &&
            mapping.Action is ButtonAction.MuteChannel or ButtonAction.GlobalMute or ButtonAction.MediaPlayPause;

        /// <summary>
        /// Executes a short- or long-press binding of a button and refreshes latched indicators.
        /// Must be called on the UI thread.
        /// </summary>
        private void ExecuteButtonBinding(ButtonMapping mapping, ButtonActionBinding binding)
        {
            EnsureButtonHandlers();
            _buttonActionHandler.ExecuteAction(binding);

            if (binding.Action is ButtonAction.MuteChannel or ButtonAction.GlobalMute)
            {
                UpdateMuteButtonIndicatorsCore();
            }
            else if (binding.Action == ButtonAction.MediaPlayPause)
            {
                _playPauseState = !_playPauseState;

                var indicator = _buttonIndicators.FirstOrDefault(b => b.ButtonIndex == mapping.ButtonIndex);
                if (indicator != null && IsLatchedIndicator(mapping))
                {
                    indicator.IsPressed = _playPauseState;
                }
            }
        }

        private void HandleSliderData(string data)
        {
            if (string.IsNullOrWhiteSpace(data)) return;

            try
            {
                if (!data.Contains('|') && !float.TryParse(data, out _))
                {

                    return;
                }

                string[] frame = data.Split('|');
                if (frame.Length == 0) return;

                // Keep only the newest frame and queue at most one UI update. Each frame holds every
                // slider's absolute position, so skipping older ones loses nothing. Queueing every
                // frame (about 80 a second) builds an ever-growing backlog when volume calls are
                // slow, and the sliders then lag or keep moving long after the hardware stopped.
                // Button changes take the pending frame themselves (HandleButtonPress), so hold
                // layers still see slider movement in the order it happened.
                var token = _sliderFrames.Offer(frame);
                if (token == null) return;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var parts = _sliderFrames.TakeForUpdate(token.Value);
                    if (parts != null) ApplySliderFrame(parts);
                }));
            }
            catch (Exception ex)
            {
            }
        }

        /// <summary>Applies one serial slider frame. Must be called on the UI thread.</summary>
        private void ApplySliderFrame(string[] parts)
        {
            try
            {
                if (SliderLayoutReconciler.IsRebuildWarranted(_channelControls.Count, parts.Length))
                {
                    // One disagreeing count is far more likely a damaged frame than a
                    // hardware change; wait for the device to repeat the count and hold it.
                    if (!_sliderCountStabilizer.Accepts(parts.Length, DateTime.Now))
                    {
                        return;
                    }

                    var previousTargets = _channelControls.Select(c => c.AudioTargets).ToList();
                    _expectedSliderCount = parts.Length;
                    GenerateSliders(parts.Length);
                    AutoSizeToChannels();

                    // GenerateSliders refills from the profile, so carry the mappings
                    // already in use across the change instead.
                    var restoredTargets = _channelControls.Select(c => c.AudioTargets).ToList();
                    var mergedTargets = SliderLayoutReconciler.ApplyPreviousMappings(
                        restoredTargets, previousTargets, _channelControls.Count);
                    for (int i = 0; i < _channelControls.Count; i++)
                    {
                        _channelControls[i].AudioTargets = mergedTargets[i];
                    }

                    // GenerateSliders clears both and nothing else restores them; without
                    // this, saving and volume application stay off for the session.
                    _allowVolumeApplication = true;
                    _isInitializing = false;

                    SyncMuteStates();

                    if (!_timerCoordinator.IsMetersRunning)
                    {
                        _timerCoordinator.StartMeters();
                    }

                    // Deliberately does not save: persisting a hardware-detected count let one
                    // truncated payload destroy the mappings. The next ordinary save persists.
                    return;
                }

                // A frame that agrees with the layout contradicts any pending change.
                _sliderCountStabilizer.Reset(_channelControls.Count);

                // Process slider data
                int maxIndex = Math.Min(parts.Length, _channelControls.Count);

                for (int i = 0; i < maxIndex; i++)
                {
                    if (!float.TryParse(parts[i].Trim(), out float rawValue)) continue;

                    var ctrl = _channelControls[i];
                    var targets = ctrl.AudioTargets;

                    // Check for inline mute trigger (9999)
                    if (rawValue >= INLINE_MUTE_TRIGGER - 0.5f && rawValue <= INLINE_MUTE_TRIGGER + 0.5f)
                    {
                        // Mute this channel via inline mute
                        if (!_inlineMutedChannels.Contains(i))
                        {
                            _inlineMutedChannels.Add(i);
                            ctrl.SetMuted(true, applyToAudio: true);
                            UpdateMuteButtonIndicators(); // Update button indicators

                        }
                        // Don't update slider position when muted
                        continue;
                    }
                    else
                    {
                        // Normal value range - unmute if it was inline-muted
                        if (_inlineMutedChannels.Contains(i))
                        {
                            _inlineMutedChannels.Remove(i);
                            ctrl.SetMuted(false, applyToAudio: true);
                            UpdateMuteButtonIndicators(); // Update button indicators

                        }
                    }

                    // Process normal slider value
                    float level = rawValue;
                    if (level <= 10) level = 0;
                    if (level >= 1013) level = 1023;

                    level = Math.Clamp(level / 1023f, 0f, 1f);
                    if (InvertSliderCheckBox.IsChecked ?? false)
                        level = 1f - level;

                    if (_useExponentialVolume)
                        level = (MathF.Pow(_exponentialVolumeFactor, level) / (_exponentialVolumeFactor - 1)) - (1 / (_exponentialVolumeFactor - 1));

                    // Hold layers: a held button may redirect this slider to other targets.
                    // After any routing switch the value is ignored until the slider actually moves.
                    if (_buttonGestures != null && _allowVolumeApplication)
                    {
                        if (!_buttonGestures.RouteSliderValue(i, level, out var layerTargets))
                            continue;

                        if (layerTargets != null)
                        {
                            // The layer has no mute of its own: leave each destination's mute state alone
                            ApplyVolumeToTargets(ctrl, layerTargets, level, isMuted: null);
                            continue;
                        }
                    }

                    if (targets.Count == 0) continue;

                    float currentVolume = ctrl.CurrentVolume;
                    if (Math.Abs(currentVolume - level) < 0.01f) continue;

                    // Keep UI responsive
                    ctrl.SmoothAndSetVolume(level, suppressEvent: !_allowVolumeApplication, disableSmoothing: _disableSmoothing);

                    if (_allowVolumeApplication)
                    {
                        ApplyVolumeToTargets(ctrl, targets, level);
                        ShowVolumeOverlay(); // Let the overlay handle its own focus prevention
                    }
                }

                // Enable volume application after first successful data processing
                if (!_allowVolumeApplication)
                {
                    _allowVolumeApplication = true;
                    _isInitializing = false;


                    SyncMuteStates();

                    if (!_timerCoordinator.IsMetersRunning)
                    {
                        _timerCoordinator.StartMeters();
                    }
                }
            }
            catch (Exception ex)
            {
            }
        }

        private void InitializeThemeSelector()
        {
            var themes = new List<ThemeOption>
            {
                new ThemeOption("Dark", "Dark", "🌑", "/Themes/DarkTheme.xaml"),
                new ThemeOption("Light", "Light", "☀️", "/Themes/LightTheme.xaml"),
                new ThemeOption("Arctic", "Arctic", "❄️", "/Themes/ArcticTheme.xaml"),
                new ThemeOption("Cyberpunk", "Cyberpunk", "🔮", "/Themes/CyberpunkTheme.xaml"),
                new ThemeOption("Dracula", "Dracula", "🧛", "/Themes/DraculaTheme.xaml"),
                new ThemeOption("Forest", "Forest", "🌲", "/Themes/ForestTheme.xaml"),
                new ThemeOption("Nord", "Nord", "🌌", "/Themes/NordTheme.xaml"),
                new ThemeOption("Ocean", "Ocean", "🌊", "/Themes/OceanTheme.xaml"),
                new ThemeOption("Sunset", "Sunset", "🌅", "/Themes/SunsetTheme.xaml"),
                new ThemeOption("Halloween", "Halloween", "🎃", "/Themes/HalloweenTheme.xaml"),
                new ThemeOption("Christmas", "Christmas", "🎄", "/Themes/ChristmasTheme.xaml"),
                new ThemeOption("Diwali", "Diwali", "🪔", "/Themes/DiwaliTheme.xaml"),
                new ThemeOption("Hanukkah", "Hanukkah", "🕎", "/Themes/HanukkahTheme.xaml"),
                new ThemeOption("Eid", "Eid", "🌙", "/Themes/EidTheme.xaml"),
                new ThemeOption("LunarNewYear", "Lunar New Year", "🧧", "/Themes/LunarNewYearTheme.xaml")
            };

            ThemeSelector.ItemsSource = themes;

            // Load saved theme or default to Dark
            string savedTheme = _settingsManager.AppSettings.SelectedTheme ?? "Dark";
            var selectedTheme = themes.FirstOrDefault(t => t.Name == savedTheme) ?? themes[0];
            ThemeSelector.SelectedItem = selectedTheme;
        }

        private void InvertSlider_Checked(object sender, RoutedEventArgs e)
        {
            _settingsManager.SaveInvertState(true);
        }

        private void InvertSlider_Unchecked(object sender, RoutedEventArgs e)
        {
            _settingsManager.SaveInvertState(false);
        }

        private bool IsInteractiveElement(DependencyObject? source)
        {
            while (source != null)
            {
                if (source is ButtonBase || source is ComboBox || source is TextBoxBase || source is PasswordBox || source is Slider)
                    return true;
                source = VisualTreeHelper.GetParent(source);
            }
            return false;
        }

        private void LoadAvailablePorts()
        {
            try
            {
                var availablePorts = SerialPort.GetPortNames();
                string currentSelection = ComPortSelector.SelectedItem as string;

                ComPortSelector.ItemsSource = availablePorts;



                // Try to restore previous selection first
                if (!string.IsNullOrEmpty(currentSelection) && availablePorts.Contains(currentSelection))
                {
                    ComPortSelector.SelectedItem = currentSelection;

                }
                else if (!string.IsNullOrEmpty(_serialManager.LastConnectedPort) && availablePorts.Contains(_serialManager.LastConnectedPort))
                {
                    ComPortSelector.SelectedItem = _serialManager.LastConnectedPort;

                }
                else if (!string.IsNullOrEmpty(_settingsManager.AppSettings.PortName) && availablePorts.Contains(_settingsManager.AppSettings.PortName))
                {
                    ComPortSelector.SelectedItem = _settingsManager.AppSettings.PortName;

                }
                else if (availablePorts.Length > 0)
                {
                    // Don't auto-select first port - force user to manually select
                    // This prevents connecting to wrong devices on startup
                    ComPortSelector.SelectedIndex = -1;

                }
                else
                {
                    ComPortSelector.SelectedIndex = -1;

                }
            }
            catch (Exception ex)
            {

                ComPortSelector.ItemsSource = new string[0];
                ComPortSelector.SelectedIndex = -1;
            }
        }

        /// <summary>
        /// Loads all profiles into the profile selector ComboBox
        /// </summary>
        private void LoadProfilesIntoUI()
        {
            try
            {
                var profileNames = _profileManager.GetProfileNames();

                ProfileSelector.SelectionChanged -= ProfileSelector_SelectionChanged;
                ProfileSelector.ItemsSource = profileNames;
                ProfileSelector.SelectedItem = _profileManager.ActiveProfile.Name;
                ProfileSelector.SelectionChanged += ProfileSelector_SelectionChanged;


            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Profiles] Error loading profiles into UI: {ex.Message}");

            }
        }

        private void LoadSavedPortName()
        {
            try
            {
                string savedPort = _settingsManager.LoadSavedPortName();
                if (!string.IsNullOrWhiteSpace(savedPort))
                {

                }
            }
            catch (Exception ex)
            {

            }
        }

        private void LoadSettingsWithoutSerialConnection()
        {
            // CRITICAL: Set _isInitializing BEFORE modifying any UI controls
            // This prevents checkbox change events from calling SaveSettings() during profile load
            _isInitializing = true;

            try
            {
                // Load settings from the active profile
                var settings = _profileManager.GetActiveProfileSettings();
                _settingsManager.AppSettings = settings;



                // Apply UI settings - apply saved theme if available
                if (!string.IsNullOrEmpty(settings.SelectedTheme))
                {
                    // Theme will be applied by InitializeThemeSelector
                    // which runs earlier and selects the correct theme
                }
                else
                {
                    // Fallback for old settings without SelectedTheme
                    ApplyTheme(settings.IsDarkTheme ? "Dark" : "Light");
                }
                InvertSliderCheckBox.IsChecked = settings.IsSliderInverted;
                ShowSlidersCheckBox.IsChecked = settings.VuMeters;

                SetMeterVisibilityForAll(settings.VuMeters);
                DisableSmoothingCheckBox.IsChecked = settings.DisableSmoothing;
                UseExponentialVolumeCheckBox.IsChecked = settings.UseExponentialVolume;

                ExponentialVolumeFactorSlider.Value = settings.ExponentialVolumeFactor;

                _settingsManager.ValidateOverlayPosition();

                // Handle startup settings
                StartOnBootCheckBox.Checked -= StartOnBootCheckBox_Checked;
                StartOnBootCheckBox.Unchecked -= StartOnBootCheckBox_Unchecked;

                bool isInStartup = _systemIntegrationService.IsStartupEnabled();
                settings.StartOnBoot = isInStartup;
                StartOnBootCheckBox.IsChecked = isInStartup;

                StartOnBootCheckBox.Checked += StartOnBootCheckBox_Checked;
                StartOnBootCheckBox.Unchecked += StartOnBootCheckBox_Unchecked;

                StartMinimizedCheckBox.IsChecked = settings.StartMinimized;
                StartMinimizedCheckBox.Checked += StartMinimizedCheckBox_Checked;

                // Generate sliders from saved settings
                if (settings.SliderTargets != null && settings.SliderTargets.Count > 0)
                {
                    _expectedSliderCount = settings.SliderTargets.Count;
                    GenerateSliders(settings.SliderTargets.Count);
                }
                else
                {
                    _expectedSliderCount = 4;
                    GenerateSliders(4);
                }

                _hasLoadedInitialSettings = true;

                foreach (var ctrl in _channelControls)
                    ctrl.SetMeterVisibility(settings.VuMeters);

                // Initialize overlay service with settings
                _overlayService.UpdateSettings(settings);

                // If overlay is enabled and autohide is disabled, show it immediately after startup
                if (settings.OverlayEnabled && settings.OverlayTimeoutSeconds == AppSettings.OverlayNoTimeout)
                {
                    var startupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
                    startupTimer.Tick += (s, e) =>
                    {
                        startupTimer.Stop();
                        ShowVolumeOverlay();

                    };
                    startupTimer.Start();
                }

                // Reset initialization flag so profile switching works
                _isInitializing = false;
            }
            catch (Exception ex)
            {

                _expectedSliderCount = 4;
                GenerateSliders(4);
                _hasLoadedInitialSettings = true;
                _isInitializing = false;
            }
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            // If user clicked the X button (not exiting via menu), minimize to tray instead
            if (!_isExiting)
            {
                e.Cancel = true; // Cancel the close operation
                this.WindowState = WindowState.Minimized;
                this.Hide();
                MyNotifyIcon.Visibility = Visibility.Visible;


                return;
            }

            // Actually exiting - perform cleanup

            _isClosing = true;

            try
            {
                // Stop all timers
                _timerCoordinator?.Dispose();

                // Cleanup serial connection
                _serialManager?.Dispose();

                // Cleanup overlay
                _overlayService?.Dispose();

                // Dispose device enumerator
                _deviceEnumerator?.Dispose();

                // Final cleanup
                ServiceLocator.Dispose();
            }
            catch (Exception ex)
            {

            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            SliderPanel.Visibility = Visibility.Visible;
            StartOnBootCheckBox.IsChecked = _settingsManager.AppSettings.StartOnBoot;

            // Autosize once when layout completes
            this.Dispatcher.BeginInvoke(() => AutoSizeToChannels(), DispatcherPriority.ApplicationIdle);


        }

        private void MaxButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MyNotifyIcon_Click(object sender, EventArgs e)
        {
            if (this.WindowState == WindowState.Minimized)
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.InvalidateMeasure();
                this.UpdateLayout();
            }
            else
            {
                this.WindowState = WindowState.Minimized;
                this.Hide();
            }
        }

        /// <summary>
        /// Creates a new profile
        /// </summary>
        private void NewProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Save current profile before creating new one
                SaveSettings();

                // Prompt for profile name
                string newName = InputDialog.Show("New Profile", "Enter a name for the new profile:", "", this);

                if (string.IsNullOrWhiteSpace(newName))
                    return;

                // Ask if they want to copy current settings
                var result = ConfirmationDialog.ShowYesNoCancel("Copy Settings?",
                    "Do you want to copy the current profile's settings to the new profile?\n\n" +
                    "Yes: Copy current settings\n" +
                    "No: Start with default settings\n" +
                    "Cancel: Don't create profile",
                    this);

                if (result == ConfirmationDialog.ButtonResult.Cancel)
                    return;

                bool copyFromActive = result == ConfirmationDialog.ButtonResult.Yes;

                if (_profileManager.CreateProfile(newName, copyFromActive))
                {
                    LoadProfilesIntoUI();
                    ProfileSelector.SelectedItem = newName;

                    ConfirmationDialog.ShowOK("Success",
                        $"Profile '{newName}' created successfully!", this);
                }
                else
                {
                    ConfirmationDialog.ShowOK("Error",
                        $"Failed to create profile '{newName}'. A profile with this name may already exist.", this);
                }
            }
            catch (Exception ex)
            {
                ConfirmationDialog.ShowOK("Error",
                    $"Error creating profile: {ex.Message}", this);
            }
        }

        private void OnOverlayPositionChanged(object sender, OverlayPositionChangedEventArgs e)
        {


            if (_settingsManager.AppSettings != null)
            {
                _settingsManager.AppSettings.OverlayX = e.X;
                _settingsManager.AppSettings.OverlayY = e.Y;

                // Save screen information for multi-monitor support
                var screenInfo = DeejNG.Core.Helpers.ScreenPositionManager.GetScreenInfo(e.X, e.Y);
                _settingsManager.AppSettings.OverlayScreenDevice = screenInfo.DeviceName;
                _settingsManager.AppSettings.OverlayScreenBounds = screenInfo.Bounds;



                // Trigger debounced save to settings.json (includes position AND screen info)
                _timerCoordinator.TriggerPositionSave();


            }
            else
            {

            }
        }

        private void OnSystemResumed(object sender, EventArgs e)
        {


            // Run reinit on UI thread with background priority to avoid focus stealing
            Dispatcher.BeginInvoke(() =>
            {
                try
                {
                    // The overlay's render surface may not survive hibernation
                    _overlayService.Reset();

                    // Refresh audio device references
                    RefreshAudioDevices();

                    // Restart timers
                    _timerCoordinator.StartMeters();
                    _timerCoordinator.StartSessionCache();

                    // Reconnect serial if it was connected before
                    if (!_serialManager.IsConnected && _serialManager.ShouldAttemptReconnect())
                    {

                        _timerCoordinator.StartSerialReconnect();
                    }

                    // Force session cache update
                    UpdateSessionCache();

                    // Re-sync mute states
                    _hasSyncedMuteStates = false;
                    SyncMuteStates();

                    // Re-enable volume application after short delay
                    var enableTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    enableTimer.Tick += (s, args) =>
                    {
                        enableTimer.Stop();
                        _allowVolumeApplication = true;

                    };
                    enableTimer.Start();


                }
                catch (Exception ex)
                {

                }
            }, DispatcherPriority.Background);
        }

        private void OnSystemResuming(object sender, EventArgs e)
        {


            // Prevent UI operations during early resume
            _allowVolumeApplication = false;
        }

        private void OnSystemSuspending(object sender, EventArgs e)
        {


            // Stop timers to prevent errors during sleep
            _timerCoordinator.StopMeters();
            _timerCoordinator.StopSessionCache();

            // Force save overlay position and settings before sleep
            if (_settingsManager?.AppSettings != null)
            {
                try
                {
                    _settingsManager.SaveSettings(_settingsManager.AppSettings);

                }
                catch (Exception ex)
                {

                }
            }

            // Hide overlay to prevent positioning issues
            _overlayService?.HideOverlay();
        }

        private void PositionSaveTimer_Tick(object sender, EventArgs e)
        {
            // Save directly - the save operation is fast enough and this timer
            // only fires occasionally (debounced). Using Task.Run was creating
            // unnecessary thread pool work items that accumulated over time.
            try
            {
                // Update active profile with current settings and save
                _profileManager.UpdateActiveProfileSettings(_settingsManager.AppSettings);
                _profileManager.SaveProfiles();

            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PositionSaveTimer] Failed to save profile: {ex}");
            }
        }

        /// <summary>
        /// Handles profile selection change
        /// </summary>
        private void ProfileSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || ProfileSelector.SelectedItem == null)
                return;

            string selectedProfile = ProfileSelector.SelectedItem.ToString();
            string currentProfile = _profileManager.ActiveProfile?.Name ?? "unknown";

            Debug.WriteLine($"[Profile] Switching from '{currentProfile}' to '{selectedProfile}'");

            // Log current slider targets before saving
            var currentTargets = _channelControls.Select(c => c.AudioTargets?.FirstOrDefault()?.Name ?? "empty").ToList();
            Debug.WriteLine($"[Profile] Current UI targets before save: {string.Join(", ", currentTargets)}");

            // CRITICAL FIX: Save current profile's settings before switching
            SaveSettings();

            // Log what was saved to current profile
            var savedSettings = _profileManager.GetActiveProfileSettings();
            var savedTargets = savedSettings?.SliderTargets?.Select(t => t?.FirstOrDefault()?.Name ?? "empty").ToList() ?? new List<string>();
            Debug.WriteLine($"[Profile] Saved targets for '{currentProfile}': {string.Join(", ", savedTargets)}");

            if (_profileManager.SwitchToProfile(selectedProfile))
            {
                // Log new profile's targets before loading
                var newSettings = _profileManager.GetActiveProfileSettings();
                var newTargets = newSettings?.SliderTargets?.Select(t => t?.FirstOrDefault()?.Name ?? "empty").ToList() ?? new List<string>();
                Debug.WriteLine($"[Profile] New profile '{selectedProfile}' targets: {string.Join(", ", newTargets)}");

                // Reload settings from the new profile
                LoadSettingsWithoutSerialConnection();

                // Log UI targets after loading
                var loadedTargets = _channelControls.Select(c => c.AudioTargets?.FirstOrDefault()?.Name ?? "empty").ToList();
                Debug.WriteLine($"[Profile] UI targets after load: {string.Join(", ", loadedTargets)}");

                // Update serial port if it changed
                string newPort = _profileManager.GetActiveProfileSettings().PortName;
                if (!string.IsNullOrEmpty(newPort))
                {
                    ComPortSelector.SelectedItem = newPort;
                }

                ConfirmationDialog.ShowOK("Profile Changed",
                    $"Switched to profile: {selectedProfile}", this);
            }
        }

        private void RefreshAudioDevices()
        {
            try
            {
                // Refresh default audio device
                _audioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _systemVolume = _audioDevice.AudioEndpointVolume;

                // Re-register volume notification
                _systemVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification;
                _systemVolume.OnVolumeNotification += AudioEndpointVolume_OnVolumeNotification;

                // Refresh device caches
                _deviceManager.RefreshCaches();

                // Clear cached sessions
                _sessionIdCache.Clear();
                _cachedSessionsForMeters = null;
                _cachedAudioDevice = null;


            }
            catch (Exception ex)
            {

            }
        }

        /// <summary>
        /// Renames the current profile
        /// </summary>
        private void RenameProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string currentName = _profileManager.ActiveProfile.Name;
                string newName = InputDialog.Show("Rename Profile",
                    $"Enter a new name for profile '{currentName}':", currentName, this);

                if (string.IsNullOrWhiteSpace(newName) || newName == currentName)
                    return;

                if (_profileManager.RenameProfile(currentName, newName))
                {
                    LoadProfilesIntoUI();

                    ConfirmationDialog.ShowOK("Success",
                        $"Profile renamed from '{currentName}' to '{newName}'", this);
                }
                else
                {
                    ConfirmationDialog.ShowOK("Error",
                        $"Failed to rename profile. A profile named '{newName}' may already exist.", this);
                }
            }
            catch (Exception ex)
            {
                ConfirmationDialog.ShowOK("Error",
                    $"Error renaming profile: {ex.Message}", this);
            }
        }

        private void SaveSettings()
        {
            if (_isInitializing || !_hasLoadedInitialSettings)
            {
                Debug.WriteLine($"[SaveSettings] Skipped - _isInitializing={_isInitializing}, _hasLoadedInitialSettings={_hasLoadedInitialSettings}");
                return;
            }

            try
            {
                if (_channelControls.Count == 0)
                {
                    Debug.WriteLine("[SaveSettings] Skipped - no channel controls");
                    return;
                }

                var sliderTargets = _channelControls.Select(c => c.AudioTargets ?? new List<AudioTarget>()).ToList();
                Debug.WriteLine($"[SaveSettings] Saving to profile '{_profileManager.ActiveProfile?.Name}'");
                for (int i = 0; i < sliderTargets.Count; i++)
                {
                    var targets = sliderTargets[i];
                    Debug.WriteLine($"[SaveSettings]   Slider {i}: {string.Join(", ", targets.Select(t => t?.Name ?? "null"))} (Count={targets.Count})");
                }



                // BUGFIX: Preserve PortName from AppSettings instead of CurrentPort
                // CurrentPort is empty when not connected, which would wipe out the saved port
                string portToSave = !string.IsNullOrEmpty(_serialManager.CurrentPort)
                    ? _serialManager.CurrentPort
                    : _settingsManager.AppSettings.PortName;



                var settings = _settingsManager.CreateSettingsFromUI(
                    portToSave,
                    sliderTargets,
                    isDarkTheme,
                    InvertSliderCheckBox.IsChecked ?? false,
                    ShowSlidersCheckBox.IsChecked ?? true,
                    StartOnBootCheckBox.IsChecked ?? false,
                    StartMinimizedCheckBox.IsChecked ?? false,
                    DisableSmoothingCheckBox.IsChecked ?? false,
                    UseExponentialVolumeCheckBox.IsChecked ?? false,
                    (float)ExponentialVolumeFactorSlider.Value,
                    // BUGFIX: Use baud rate from AppSettings instead of CurrentBaudRate
                    // This ensures user's baud rate selection is preserved even if not connected
                    _settingsManager.AppSettings.BaudRate > 0 ? _settingsManager.AppSettings.BaudRate : _serialManager.CurrentBaudRate
                );

                // Update active profile and save to profiles.json
                _profileManager.UpdateActiveProfileSettings(settings);
                _profileManager.SaveProfiles();

                // BUGFIX: Also save to settings.json to maintain consistency
                // This ensures both profile system and legacy settings file stay in sync
                _settingsManager.SaveSettings(settings);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SaveSettings] Failed: {ex}");
            }
        }

        private void SerialReconnectTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing || !_serialManager.ShouldAttemptReconnect())
            {

                _timerCoordinator.StopSerialReconnect();
                return;
            }



            // Update UI to show attempting reconnection with background priority to prevent focus stealing
            Dispatcher.BeginInvoke(() =>
            {
                ConnectionStatus.Text = "Attempting to reconnect...";
                ConnectionStatus.Foreground = Brushes.Orange;
            }, DispatcherPriority.Background);

            if (_serialManager.TryConnectToSavedPort(
                _settingsManager.AppSettings.PortName,
                _settingsManager.AppSettings.BaudRate > 0 ? _settingsManager.AppSettings.BaudRate : 9600))
            {

                return; // The Connected event will stop the timer
            }

            // FIX: Don't blindly connect to first available port - wait for user selection
            // This prevents connecting to wrong devices (e.g., joysticks, other controllers)
            try
            {
                var availablePorts = SerialPort.GetPortNames();

                if (availablePorts.Length == 0)
                {

                    Dispatcher.BeginInvoke(() =>
                    {
                        ConnectionStatus.Text = "Waiting for device...";
                        ConnectionStatus.Foreground = Brushes.Orange;
                        LoadAvailablePorts();
                    }, DispatcherPriority.Background);
                    return;
                }



                // Update UI to prompt user to select the correct port
                Dispatcher.BeginInvoke(() =>
                {
                    ConnectionStatus.Text = $"Please select correct COM port ({availablePorts.Length} available)";
                    ConnectionStatus.Foreground = Brushes.Orange;
                    LoadAvailablePorts();
                }, DispatcherPriority.Background);
            }
            catch (Exception ex)
            {

                Dispatcher.BeginInvoke(() =>
                {
                    ConnectionStatus.Text = "Connection failed - check ports manually";
                    ConnectionStatus.Foreground = Brushes.Red;
                }, DispatcherPriority.Background);
            }
        }

        private void SerialWatchdogTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing)
                return;

            _serialManager.CheckConnection();
        }

        private void SessionCacheTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing) return;

            try
            {
                UpdateSessionCache();
                RefreshAppMuteStates();
            }
            catch (Exception ex)
            {

            }
        }

        // Session handlers are only registered at startup, resume and layout changes, so an app
        // started (or added to a slider) later sends no mute reports. Read those states instead.
        private void RefreshAppMuteStates()
        {
            if (!_allowVolumeApplication || _audioDevice == null) return;

            var mutedByApp = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var sessions = _audioDevice.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                try
                {
                    var session = sessions[i];
                    if (session == null || session.State == AudioSessionState.AudioSessionStateExpired) continue;

                    string name = AudioUtilities.GetProcessNameSafely((int)session.GetProcessID);
                    if (string.IsNullOrEmpty(name)) continue;

                    // An app with several sessions counts as muted when all of them are
                    name = System.IO.Path.GetFileNameWithoutExtension(name);
                    bool muted = session.SimpleAudioVolume.Mute;
                    mutedByApp[name] = mutedByApp.TryGetValue(name, out var others) ? others && muted : muted;
                }
                catch (Exception)
                {
                    // The session ended while being read
                }
            }

            foreach (var ctrl in _channelControls)
            {
                foreach (var target in ctrl.AudioTargets)
                {
                    if (ChannelMuteState.IsNamedApp(target) &&
                        mutedByApp.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(target.Name.Trim()), out var muted))
                    {
                        ctrl.ApplyExternalMute(target, muted);
                    }
                }
            }
        }

        private void SetMeterVisibilityForAll(bool show)
        {
            _metersEnabled = show;

            foreach (var ctrl in _channelControls)
            {
                ctrl.SetMeterVisibility(show);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            var settingsWindow = new SettingsWindow { Owner = this };
            settingsWindow.Show();
        }

        private void SetupAutomaticWebSocketConnection()
        {
            var settings = _settingsManager.AppSettings;
            _wsManager.Configure(settings.WebSocketHost, settings.WebSocketPort);

            int attempts = 0;
            const int maxAttempts = 3;
            var attemptTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };

            attemptTimer.Tick += async (s, e) =>
            {
                attempts++;
                await _wsManager.ConnectAsync();

                if (_wsManager.IsConnected)
                {
                    attemptTimer.Stop();
                    Dispatcher.BeginInvoke(() => UpdateConnectionStatus(), DispatcherPriority.Background);
                    return;
                }

                if (attempts >= maxAttempts)
                {
                    attemptTimer.Stop();
                    if (_wsManager.ShouldAttemptReconnect)
                        _timerCoordinator.StartWsReconnect();
                    Dispatcher.BeginInvoke(() => UpdateConnectionStatus(), DispatcherPriority.Background);
                }
            };

            attemptTimer.Start();
        }

        private void SendWebSocketChannelNames()
        {
            if (_settingsManager.AppSettings.ConnectionMode != ConnectionMode.WebSocket || !_wsManager.IsConnected) return;
            var names = _channelControls.Take(5).Select(c => GetChannelLabel(c)).ToArray();
            _ = _wsManager.SendConfigAsync(names, _settingsManager.AppSettings.OledScreensaverTimeoutSeconds, _settingsManager.AppSettings.OledEncoderSensitivity);
        }

        /// <summary>
        /// Reads the actual current Windows volume (0–1) and mute state for a channel's targets.
        /// Returns (volume, muted). Uses the first target that returns a valid reading.
        /// Falls back to the current slider position if no target can be read.
        /// </summary>
        /// <summary>
        /// Returns the session collection already being maintained by UpdateMeters.
        /// Avoids calling AudioSessionManager (which creates a new COM wrapper each call).
        /// </summary>
        private SessionCollection? GetCachedSessions() => _cachedSessionsForMeters;

        /// <summary>
        /// Reads the actual current Windows volume (0–1) and mute state for a channel's targets.
        /// <paramref name="sessions"/> must be pre-fetched by the caller (once per batch) to avoid
        /// creating a new MMDevice COM object per channel per call.
        /// Falls back to the current slider position if no target can be read.
        /// </summary>
        private (float volume, bool muted) ReadWindowsVolumeForChannel(ChannelControl ctrl, SessionCollection? sessions)
        {
            if (ctrl.AudioTargets == null || ctrl.AudioTargets.Count == 0)
                return (ctrl.CurrentVolume, ctrl.IsMuted);

            foreach (var target in ctrl.AudioTargets)
            {
                try
                {
                    if (string.Equals(target.Name, "system", StringComparison.OrdinalIgnoreCase))
                    {
                        // The COM RCW can become separated if the MMDevice was recycled
                        // (e.g. during settings load or device change). Always try the
                        // existing object first; on failure, re-acquire from a fresh endpoint.
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            try
                            {
                                if (_systemVolume != null)
                                {
                                    float vol = _systemVolume.MasterVolumeLevelScalar;
                                    bool muted = _systemVolume.Mute;
                                    return (Math.Clamp(vol, 0f, 1f), muted);
                                }
                            }
                            catch (InvalidComObjectException)
                            {
                                // RCW separated — fall through to re-acquire below
                            }

                            // Re-acquire from a fresh default endpoint
                            try
                            {
                                _audioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                                _systemVolume = _audioDevice.AudioEndpointVolume;
                                Debug.WriteLine("[ReadVol] Re-acquired _systemVolume (stale RCW)");
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"[ReadVol] Failed to re-acquire _systemVolume: {ex.Message}");
                                break;
                            }
                        }
                        continue;
                    }

                    if (target.IsInputDevice)
                    {
                        var dev = _deviceManager.GetInputDevice(target.Name);
                        if (dev != null)
                        {
                            float vol = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                            bool muted = dev.AudioEndpointVolume.Mute;
                            return (Math.Clamp(vol, 0f, 1f), muted);
                        }
                        continue;
                    }

                    if (target.IsOutputDevice)
                    {
                        var dev = _deviceManager.GetOutputDevice(target.Name);
                        if (dev != null)
                        {
                            float vol = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
                            bool muted = dev.AudioEndpointVolume.Mute;
                            return (Math.Clamp(vol, 0f, 1f), muted);
                        }
                        continue;
                    }

                    // "unmapped" — read the average volume of all sessions not assigned to a channel
                    if (string.Equals(target.Name, "unmapped", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sessions != null)
                        {
                            var mappedApps = GetAllMappedApplications();
                            mappedApps.Remove("unmapped");
                            mappedApps.Remove("current");

                            float totalVol = 0f;
                            int matchCount = 0;
                            for (int si = 0; si < sessions.Count; si++)
                            {
                                try
                                {
                                    var session = sessions[si];
                                    if (session == null) continue;
                                    int pid = (int)session.GetProcessID;
                                    if (pid == 0 || pid == 4 || pid == 8) continue; // system processes
                                    string procName = AudioUtilities.GetProcessNameSafely(pid);
                                    if (string.IsNullOrEmpty(procName)) continue;
                                    string procLower = procName.ToLowerInvariant();
                                    string procNoExt = System.IO.Path.GetFileNameWithoutExtension(procLower);
                                    if (mappedApps.Contains(procLower) || mappedApps.Contains(procNoExt))
                                        continue; // assigned to another channel
                                    totalVol += session.SimpleAudioVolume.Volume;
                                    matchCount++;
                                }
                                catch { }
                            }
                            if (matchCount > 0)
                                return (Math.Clamp(totalVol / matchCount, 0f, 1f), false);
                        }
                        // No unmapped sessions found — use system volume as a sensible default
                        if (_systemVolume != null)
                            return (Math.Clamp(_systemVolume.MasterVolumeLevelScalar, 0f, 1f), false);
                        continue;
                    }

                    // "current" (focused app) — read the focused app's session volume
                    if (string.Equals(target.Name, "current", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sessions != null)
                        {
                            string focusTarget = AudioUtilities.GetCurrentFocusTarget();
                            if (!string.IsNullOrEmpty(focusTarget))
                            {
                                string focusLower = focusTarget.ToLowerInvariant();
                                string focusNoExt = System.IO.Path.GetFileNameWithoutExtension(focusLower);
                                for (int si = 0; si < sessions.Count; si++)
                                {
                                    try
                                    {
                                        var session = sessions[si];
                                        if (session == null) continue;
                                        int pid = (int)session.GetProcessID;
                                        string procName = AudioUtilities.GetProcessNameSafely(pid);
                                        if (string.IsNullOrEmpty(procName)) continue;
                                        string procLower = procName.ToLowerInvariant();
                                        string procNoExt = System.IO.Path.GetFileNameWithoutExtension(procLower);
                                        if (procLower == focusLower || procNoExt == focusNoExt)
                                        {
                                            float vol = session.SimpleAudioVolume.Volume;
                                            bool muted = session.SimpleAudioVolume.Mute;
                                            return (Math.Clamp(vol, 0f, 1f), muted);
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                        // No focused app found — use system volume as fallback
                        if (_systemVolume != null)
                            return (Math.Clamp(_systemVolume.MasterVolumeLevelScalar, 0f, 1f), false);
                        continue;
                    }

                    // Named app session — scan the caller-provided session collection
                    if (sessions != null)
                    {
                        string targetLower = target.Name.ToLowerInvariant();
                        string targetNoExt = System.IO.Path.GetFileNameWithoutExtension(targetLower);

                        for (int i = 0; i < sessions.Count; i++)
                        {
                            try
                            {
                                var session = sessions[i];
                                if (session == null) continue;
                                int pid = (int)session.GetProcessID;
                                string procName = AudioUtilities.GetProcessNameSafely(pid);
                                if (string.IsNullOrEmpty(procName)) continue;

                                string procLower = procName.ToLowerInvariant();
                                string procNoExt = System.IO.Path.GetFileNameWithoutExtension(procLower);

                                if (procLower == targetLower || procNoExt == targetNoExt ||
                                    procLower.Contains(targetNoExt) || targetNoExt.Contains(procNoExt))
                                {
                                    float vol = session.SimpleAudioVolume.Volume;
                                    bool muted = session.SimpleAudioVolume.Mute;
                                    return (Math.Clamp(vol, 0f, 1f), muted);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ReadVol] Exception reading target '{target.Name}': {ex.GetType().Name}: {ex.Message}");
                }
            }

            // If the target is a named app that simply isn't running, use the
            // persisted last-known volume so we don't default to zero on boot.
            var firstTarget = ctrl.AudioTargets?.FirstOrDefault();
            if (firstTarget != null && !string.IsNullOrWhiteSpace(firstTarget.Name) &&
                !firstTarget.IsInputDevice && !firstTarget.IsOutputDevice &&
                !string.Equals(firstTarget.Name, "system", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(firstTarget.Name, "unmapped", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(firstTarget.Name, "current", StringComparison.OrdinalIgnoreCase))
            {
                var lkv = _settingsManager.AppSettings.LastKnownVolumes;
                var lkm = _settingsManager.AppSettings.LastKnownMutes;
                if (lkv != null)
                {
                    // Try exact key first, then without extension
                    string key = firstTarget.Name.ToLowerInvariant();
                    string keyNoExt = System.IO.Path.GetFileNameWithoutExtension(key);
                    if (lkv.TryGetValue(key, out int savedVol) || lkv.TryGetValue(keyNoExt, out savedVol))
                    {
                        string matchedKey = lkv.ContainsKey(key) ? key : keyNoExt;
                        bool savedMute = lkm != null && (lkm.TryGetValue(key, out bool m) || lkm.TryGetValue(keyNoExt, out m)) && m;
                        Debug.WriteLine($"[ReadVol] Using persisted volume for '{matchedKey}': vol={savedVol} mute={savedMute}");
                        return (Math.Clamp(savedVol / 100f, 0f, 1f), savedMute);
                    }
                }
            }

            Debug.WriteLine($"[ReadVol] No target matched for '{firstTarget?.Name}', fallback vol={ctrl.CurrentVolume:F3}");
            return (ctrl.CurrentVolume, ctrl.IsMuted);
        }

        private async Task SendWebSocketInitialStateAsync()
        {
            // Send channel names (use first target's label per channel)
            var names = _channelControls.Take(5)
                .Select(c => GetChannelLabel(c))
                .ToArray();
            await _wsManager.SendConfigAsync(names, _settingsManager.AppSettings.OledScreensaverTimeoutSeconds, _settingsManager.AppSettings.OledEncoderSensitivity);

            // Get sessions once — prefer the already-cached collection from UpdateMeters;
            // fall back to a fresh fetch only on connect (before UpdateMeters has run).
            SessionCollection? sessions = GetCachedSessions();
            if (sessions == null)
            {
                try
                {
                    var device = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    sessions = device.AudioSessionManager.Sessions;
                }
                catch { }
            }

            // Read actual Windows volumes for each channel and sync sliders + device
            var vols = new int[Math.Min(_channelControls.Count, 5)];
            var mutes = new bool[vols.Length];

            for (int i = 0; i < vols.Length; i++)
            {
                var ctrl = _channelControls[i];
                var (windowsVol, windowsMuted) = ReadWindowsVolumeForChannel(ctrl, sessions);
                // The read covers one target only; a shared slider tracks its targets separately
                if (ctrl.AudioTargets.Count > 1) windowsMuted = ctrl.IsMuted;

                // Sync the slider to match the actual Windows volume
                ctrl.SmoothAndSetVolume(windowsVol, suppressEvent: true, disableSmoothing: true);
                if (ctrl.IsMuted != windowsMuted)
                    ctrl.SetMuted(windowsMuted, applyToAudio: false);

                // Seed / refresh the persisted volume store so apps that are currently
                // running have their volume remembered for next boot.
                PersistLastKnownVolume(ctrl, windowsVol);

                vols[i] = (int)Math.Round(windowsVol * 100f);
                mutes[i] = windowsMuted;
            }

            Debug.WriteLine($"[WS Init] Sending state: vols=[{string.Join(",", vols)}] mutes=[{string.Join(",", mutes)}]");
            try
            {
                string logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deejng_ws_init.log");
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] SendWebSocketInitialStateAsync");
                sb.AppendLine($"  _systemVolume is null: {_systemVolume == null}");
                if (_systemVolume != null)
                {
                    try { sb.AppendLine($"  _systemVolume.MasterVolumeLevelScalar = {_systemVolume.MasterVolumeLevelScalar:F4}"); }
                    catch (Exception ex) { sb.AppendLine($"  _systemVolume.MasterVolumeLevelScalar THREW: {ex.GetType().Name}: {ex.Message}"); }
                }
                sb.AppendLine($"  channelControls.Count = {_channelControls.Count}");
                for (int d = 0; d < Math.Min(_channelControls.Count, 5); d++)
                {
                    var c = _channelControls[d];
                    var tNames = c.AudioTargets?.Select(t => t.Name) ?? Enumerable.Empty<string>();
                    sb.AppendLine($"  ch{d}: targets=[{string.Join(",", tNames)}] vol={vols[d]} mute={mutes[d]} ctrl.CurrentVolume={c.CurrentVolume:F4}");
                }
                System.IO.File.WriteAllText(logPath, sb.ToString());
            }
            catch { }
            await _wsManager.SendStateAsync(vols, mutes);
            // _lastWsVols is intentionally NOT seeded here.  The device may send its stale
            // encoder positions before it processes our SendStateAsync (e.g. all zeros).
            // The first update received will calibrate _lastWsVols to the device's actual
            // state; only subsequent *changes* (encoder deltas) are then applied to Windows.
            _lastWsVols          = null;
            _lastWsMutes         = mutes;
            _wsDeviceAppliedVols = (int[])vols.Clone();
            _wsCalibrated        = false;
            // Reset button edge-detection state so stale toggle values from a previous
            // connection don't trigger false edges on the first post-calibration update.
            Array.Clear(_lastBak, 0, _lastBak.Length);
            Array.Clear(_lastCon, 0, _lastCon.Length);
            _pickerClosedThisTick = -1;

            // Seed known-running-sessions so the sync timer doesn't falsely treat
            // already-running apps as "newly started" and re-apply volume.
            _knownRunningSessions.Clear();
            if (sessions != null)
            {
                for (int s = 0; s < sessions.Count; s++)
                {
                    try
                    {
                        var session = sessions[s];
                        if (session == null) continue;
                        int pid = (int)session.GetProcessID;
                        if (pid == 0 || pid == 4 || pid == 8) continue;
                        string procName = AudioUtilities.GetProcessNameSafely(pid);
                        if (!string.IsNullOrEmpty(procName))
                            _knownRunningSessions.Add(procName.ToLowerInvariant());
                    }
                    catch { }
                }
            }

            _allowVolumeApplication = true;
            _isInitializing = false;
            SyncMuteStates();

            if (!_timerCoordinator.IsMetersRunning)
                _timerCoordinator.StartMeters();
        }

        private void HandleWebSocketUpdate(int[] vols, bool[] mutes, bool[] baks, bool[] cons)
        {
            // Record receive time before dispatching so the poll suppression window starts immediately.
            // This is set on EVERY message so rapid encoder bursts keep the window open.
            _lastWsReceiveTime = DateTime.Now;

            // Coalesce: store the latest values; only queue one dispatcher callback at a time.
            // The device sends snapshots at ≤20 Hz — only the latest matters.
            _pendingWsVols  = vols;
            _pendingWsMutes = mutes;
            _pendingWsBaks  = baks;
            _pendingWsCons  = cons;

            if (_wsUpdateQueued) return;
            _wsUpdateQueued = true;

            // Raised on threadpool — dispatch to UI
            Dispatcher.BeginInvoke(() =>
            {
                // CRITICAL: Allow new callbacks to be queued BEFORE reading values.
                // Otherwise a message arriving between the read and the flag-clear
                // would see _wsUpdateQueued==true, skip queuing, and be lost.
                _wsUpdateQueued = false;

                var latestVols  = _pendingWsVols;
                var latestMutes = _pendingWsMutes;
                var latestBaks  = _pendingWsBaks;
                var latestCons  = _pendingWsCons;

                if (!_allowVolumeApplication || _isClosing || latestVols == null) return;

                // Refresh suppress timestamp on the UI thread too, so the sync timer
                // (which also runs on UI thread) always sees the latest value.
                _lastWsReceiveTime = DateTime.Now;

                // Calibration: the very first update after connect tells us where the
                // device's encoders actually sit.  Store it as the baseline and bail out —
                // we don't apply it to Windows because the user hasn't touched anything yet.
                // Also seed _lastBak/_lastCon so their initial toggle states don't trigger
                // false edge-detection (which would open pickers on random channels).
                if (!_wsCalibrated)
                {
                    _lastWsVols   = (int[])latestVols.Clone();
                    _wsCalibrated = true;
                    if (latestMutes != null) _lastWsMutes = (bool[])latestMutes.Clone();
                    if (latestBaks != null)
                        for (int i = 0; i < Math.Min(latestBaks.Length, _lastBak.Length); i++)
                            _lastBak[i] = latestBaks[i];
                    if (latestCons != null)
                        for (int i = 0; i < Math.Min(latestCons.Length, _lastCon.Length); i++)
                            _lastCon[i] = latestCons[i];
                    return;
                }

                int count = Math.Min(latestVols.Length, Math.Min(_channelControls.Count, 5));

                // ── 1. Process BAK/CON button edge-changes (picker control) ────────────
                if (latestBaks != null && latestCons != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        bool bakChanged = i < latestBaks.Length && latestBaks[i] != _lastBak[i];
                        bool conChanged = i < latestCons.Length && latestCons[i] != _lastCon[i];

                        if (bakChanged)
                        {
                            _lastBak[i] = latestBaks[i];
                            // Rising edge only — act on press (false→true), ignore release
                            if (latestBaks[i] && _activePicker?.ChannelIndex == i)
                                CyclePicker();
                        }

                        if (conChanged)
                        {
                            _lastCon[i] = latestCons[i];
                            // Rising edge only — act on press (false→true), ignore release
                            if (latestCons[i])
                            {
                                if (_activePicker?.ChannelIndex == i)
                                    ConfirmPicker();
                                else
                                    OpenPicker(i, latestVols, latestMutes);
                            }
                        }
                    }
                }

                // ── 2. Per-channel vol/mute — suppress for the active picker channel ──
                bool anyVolumeChanged = false;
                for (int i = 0; i < count; i++)
                {
                    var ctrl = _channelControls[i];

                    // Channel whose picker just closed this tick: ClosePickerWindow already
                    // restored the correct snapshot — don't let the stale encoder position
                    // overwrite it.  (Reset at the end of the tick.)
                    if (i == _pickerClosedThisTick) continue;

                    // Picker active for this channel: scroll instead of applying vol/mute
                    if (_activePicker?.ChannelIndex == i)
                    {
                        // Use _pickerScrollRef (not _lastWsVols) for delta so that direction
                        // is always correct: _pickerScrollRef tracks the last encoder position,
                        // while _lastWsVols is frozen at the snapshot for the sync timer.
                        int prevVol = (i < _pickerScrollRef.Length) ? _pickerScrollRef[i] : latestVols[i];
                        int delta = latestVols[i] - prevVol;
                        if (delta != 0)
                        {
                            _pickerScrollRef[i] = latestVols[i]; // advance tracker
                            ScrollPicker(Math.Sign(delta));
                        }

                        // Also treat a mute-toggle as confirm (press encoder to select)
                        if (latestMutes != null && latestMutes.Length > i &&
                            _lastWsMutes != null && _lastWsMutes.Length > i &&
                            latestMutes[i] != _lastWsMutes[i])
                        {
                            ConfirmPicker();
                        }

                        continue; // Skip normal vol/mute application while picker is open
                    }

                    // Normal mode — only apply if the ENCODER actually moved since last tick.
                    // Comparing against _lastWsVols (previous device report) instead of the
                    // Windows volume prevents stale device snapshots (encoder still at 0 after
                    // connect) from overwriting Windows volumes that were set independently.
                    bool encoderMoved = _lastWsVols == null ||
                                        i >= _lastWsVols.Length ||
                                        latestVols[i] != _lastWsVols[i];
                    float level = Math.Clamp(latestVols[i] / 100f, 0f, 1f);
                    if (encoderMoved)
                    {
                        ctrl.SmoothAndSetVolume(level, suppressEvent: false, disableSmoothing: true);
                        ApplyVolumeToTargets(ctrl, ctrl.AudioTargets, level);
                        PersistLastKnownVolume(ctrl, level);
                        anyVolumeChanged = true;
                    }

                    // Only apply device mute if the DEVICE changed it (latestMutes differs from
                    // _lastWsMutes). Comparing against ctrl.IsMuted alone races with software-mute
                    // clicks: a stale "mutes[4]=false" update queued before the click fires after it
                    // and undoes the user's action. Channel 5 is most affected because enc4Count
                    // noise causes frequent updates, keeping a queued callback almost always pending.
                    bool deviceMuteChanged = latestMutes != null && latestMutes.Length > i &&
                        (_lastWsMutes == null || i >= _lastWsMutes.Length || latestMutes[i] != _lastWsMutes[i]);
                    if (deviceMuteChanged && ctrl.IsMuted != latestMutes[i])
                    {
                        ctrl.SetMuted(latestMutes[i], applyToAudio: true);
                        PersistLastKnownVolume(ctrl, ctrl.CurrentVolume);
                    }
                }

                // Show overlay once after processing all channels
                if (anyVolumeChanged)
                    ShowVolumeOverlay();

                // Record the device-reported values as the authoritative baseline.
                // Exceptions (channels whose _lastWsVols entry must NOT be overwritten):
                //   • Active picker channel — encoder is used as scroll wheel, not volume.
                //   • _pickerClosedThisTick  — ClosePickerWindow just restored the snapshot;
                //     the drifted encoder position in latestVols must not overwrite it.
                var newBaseline = (int[])latestVols.Clone();
                void FreezeChannel(int ch)
                {
                    if (_lastWsVols != null && ch >= 0 && ch < newBaseline.Length && ch < _lastWsVols.Length)
                        newBaseline[ch] = _lastWsVols[ch];
                }
                if (_activePicker != null)
                    FreezeChannel(_activePicker.ChannelIndex);
                if (_pickerClosedThisTick >= 0)
                {
                    FreezeChannel(_pickerClosedThisTick);
                    _pickerClosedThisTick = -1; // consumed
                }
                _wsDeviceAppliedVols = newBaseline;
                _lastWsVols          = newBaseline;
                if (latestMutes != null)
                    _lastWsMutes = (bool[])latestMutes.Clone();
            });
        }

        // ── Picker state machine ────────────────────────────────────────────────

        /// <summary>
        /// Opens the picker for the given channel. If another picker is already open it is
        /// closed first (one picker at a time enforced here).
        /// </summary>
        private void OpenPicker(int channelIndex, int[] currentVols, bool[] currentMutes)
        {
            if (channelIndex < 0 || channelIndex >= _channelControls.Count) return;

            // Close any existing picker without applying selection
            if (_activePicker != null)
                ClosePickerWindow();

            int snapshotVol   = (currentVols  != null && channelIndex < currentVols.Length)  ? currentVols[channelIndex]  : 0;
            bool snapshotMute = (currentMutes != null && channelIndex < currentMutes.Length) ? currentMutes[channelIndex] : false;

            // Seed the scroll reference at the current encoder position so the first
            // delta is relative to where the encoder actually is now, not the snapshot.
            if (channelIndex < _pickerScrollRef.Length)
                _pickerScrollRef[channelIndex] = snapshotVol;

            _activePicker = new ChannelPickerState
            {
                ChannelIndex  = channelIndex,
                SnapshotVol   = snapshotVol,
                SnapshotMuted = snapshotMute,
                Category      = PickerCategory.Apps,
            };

            // Force a fresh session enumeration so the Apps list isn't stale
            _audioService.ForceRefreshSessionCache();
            RefreshPickerItems();

            // Pre-select the current target in the list (if it exists)
            var ctrl = _channelControls[channelIndex];
            string currentTargetName = ctrl.AudioTargets.FirstOrDefault()?.Name ?? "";
            int preselect = _activePicker.Items.FindIndex(t =>
                string.Equals(t.Name, currentTargetName, StringComparison.OrdinalIgnoreCase));
            _activePicker.SelectedIndex = preselect >= 0 ? preselect : 0;

            string channelName = ctrl.TargetExecutable.Length > 0
                ? $"Ch {channelIndex + 1}: {ctrl.TargetExecutable}"
                : $"Channel {channelIndex + 1}";

            if (_pickerOverlay == null)
            {
                _pickerOverlay = new ChannelPickerOverlay();
                _pickerOverlay.Closed += (_, _) => { _pickerOverlay = null; _activePicker = null; };
            }

            _pickerOverlay.Refresh(_activePicker, channelName);
            _pickerOverlay.Show();

            // Tell the device to enter edit mode, update sensitivity, and show the initial item.
            // editmode is sent FIRST because it calls registerActivity() on the firmware,
            // which resets the screensaver timer.  config (which does NOT reset it) follows.
            // If config arrived first, the screensaver could fire in the gap before editmode.
            // Messages are awaited sequentially to guarantee delivery order.
            if (_settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket && _wsManager.IsConnected)
            {
                var pickerNames = _channelControls.Take(5).Select(c => GetChannelLabel(c)).ToArray();
                string? initialName = null;
                if (_activePicker.Items.Count > 0)
                {
                    initialName = _activePicker.Items[_activePicker.SelectedIndex].Name;
                    if (initialName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        initialName = initialName[..^4];
                }
                int ssTimeout = _settingsManager.AppSettings.OledScreensaverTimeoutSeconds;
                // Firmware sensitivity: 1=coarse(4vol/click), 2=medium, 4=fine(1vol/click).
                // For picker scrolling we want exactly 1 step per encoder click = finest = 4.
                _ = Task.Run(async () =>
                {
                    await _wsManager.SendEditModeAsync(channelIndex, true);
                    await _wsManager.SendConfigAsync(pickerNames, ssTimeout, 4);
                    if (initialName != null)
                        await _wsManager.SendEditItemAsync(channelIndex, initialName);
                });
            }

            Debug.WriteLine($"[Picker] Opened for channel {channelIndex} — {_activePicker.Items.Count} items in {_activePicker.Category}");
        }

        /// <summary>Cycles the picker to the next category and refreshes the item list.</summary>
        private void CyclePicker()
        {
            if (_activePicker == null || _pickerOverlay == null) return;

            _activePicker.Category = _activePicker.Category switch
            {
                PickerCategory.Apps    => PickerCategory.Inputs,
                PickerCategory.Inputs  => PickerCategory.Outputs,
                _                      => PickerCategory.Apps
            };

            RefreshPickerItems();
            _activePicker.SelectedIndex = 0;

            var ctrl = _channelControls[_activePicker.ChannelIndex];
            string channelName = $"Channel {_activePicker.ChannelIndex + 1}";
            _pickerOverlay.Refresh(_activePicker, channelName);

            Debug.WriteLine($"[Picker] Cycled to {_activePicker.Category}");
        }

        /// <summary>Moves the picker selection by <paramref name="direction"/> (+1 = down, -1 = up).</summary>
        private void ScrollPicker(int direction)
        {
            if (_activePicker == null || _pickerOverlay == null) return;
            if (_activePicker.Items.Count == 0) return;

            int newIndex = _activePicker.SelectedIndex + direction;
            newIndex = Math.Max(0, Math.Min(_activePicker.Items.Count - 1, newIndex));

            if (newIndex == _activePicker.SelectedIndex) return;
            _activePicker.SelectedIndex = newIndex;

            var ctrl = _channelControls[_activePicker.ChannelIndex];
            string channelName = $"Channel {_activePicker.ChannelIndex + 1}";
            _pickerOverlay.Refresh(_activePicker, channelName);

            // Push the highlighted item name to the device OLED
            if (_wsManager.IsConnected)
            {
                string itemName = _activePicker.Items[newIndex].Name;
                // Strip .exe suffix for a cleaner display on the OLED
                if (itemName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    itemName = itemName[..^4];
                _ = _wsManager.SendEditItemAsync(_activePicker.ChannelIndex, itemName);
            }
        }

        /// <summary>
        /// Applies the currently highlighted item as the channel's sole audio target,
        /// saves settings, sends the restored vol/mute to the device, and closes the picker.
        /// </summary>
        private void ConfirmPicker()
        {
            if (_activePicker == null) return;

            int channelIndex = _activePicker.ChannelIndex;
            var selectedTarget = (_activePicker.Items.Count > 0 && _activePicker.SelectedIndex < _activePicker.Items.Count)
                ? _activePicker.Items[_activePicker.SelectedIndex]
                : null;

            // ClosePickerWindow restores snapshot vol/mute and original encoder sensitivity
            ClosePickerWindow();

            if (selectedTarget != null && channelIndex < _channelControls.Count)
            {
                var ctrl = _channelControls[channelIndex];
                // Replace target (single-target assignment from picker)
                ctrl.AudioTargets = new List<AudioTarget> { selectedTarget };

                // Trigger the same save path as a manual target change; also re-sends
                // config with the updated channel name and original sensitivity.
                SaveSettings();
                SendWebSocketChannelNames();

                Debug.WriteLine($"[Picker] Confirmed: Ch{channelIndex + 1} → {selectedTarget.Name}");
            }
        }

        /// <summary>Closes the overlay window and clears picker state without applying selection.</summary>
        private void ClosePickerWindow()
        {
            if (_activePicker != null)
            {
                int channelIndex  = _activePicker.ChannelIndex;
                int snapshotVol   = _activePicker.SnapshotVol;
                bool snapshotMute = _activePicker.SnapshotMuted;

                bool wsConnected = _wsManager.IsConnected;
                // NOTE: Do NOT call SendWebSocketChannelNames() here.
                // ConfirmPicker calls it after ClosePickerWindow; calling it here too would send
                // config twice, which resets the device screensaver timer on every picker close.
                // For non-confirm closes (cancel / interrupt), sensitivity is restored by the next
                // SendWebSocketChannelNames() call (profile switch, reconnect, or confirm).

                // Resync PC-side state arrays to the pre-picker snapshot so the WsVolumeSyncTimer
                // doesn't see a stale difference and fight the device's own restore.
                if (_lastWsVols != null)
                {
                    var vols  = (int[])_lastWsVols.Clone();
                    var mutes = _lastWsMutes != null ? (bool[])_lastWsMutes.Clone() : new bool[vols.Length];
                    if (channelIndex < vols.Length)  vols[channelIndex]  = snapshotVol;
                    if (channelIndex < mutes.Length) mutes[channelIndex] = snapshotMute;
                    _lastWsVols          = vols;
                    _lastWsMutes         = mutes;
                    _wsDeviceAppliedVols = (int[])vols.Clone();

                    // Leave edit mode, then re-seed the device's encoder positions. Edit mode
                    // uses an unclamped count; without this the encoder can stay out of range
                    // and ignore turns until the device is reset.
                    if (wsConnected)
                    {
                        var stateVols = (int[])vols.Clone();
                        var stateMutes = (bool[])mutes.Clone();
                        _ = Task.Run(async () =>
                        {
                            await _wsManager.SendEditModeAsync(channelIndex, false);
                            await _wsManager.SendStateAsync(stateVols, stateMutes);
                        });
                    }
                }
                else if (wsConnected)
                {
                    // Tell the device to leave edit mode — it restores saved volume and normal display.
                    _ = _wsManager.SendEditModeAsync(channelIndex, false);
                }

                // Mark this channel so the current HandleWebSocketUpdate tick doesn't overwrite
                // the snapshot we just restored with the drifted encoder position.
                _pickerClosedThisTick = channelIndex;
            }

            _activePicker = null;
            if (_pickerOverlay != null)
            {
                _pickerOverlay.Close();
                _pickerOverlay = null;
            }
        }

        /// <summary>
        /// Rebuilds _activePicker.Items for the current category by querying AudioService
        /// and DeviceCacheManager.
        /// </summary>
        private void RefreshPickerItems()
        {
            if (_activePicker == null) return;

            var targets = new List<AudioTarget>();

            switch (_activePicker.Category)
            {
                case PickerCategory.Apps:
                    foreach (var name in _audioService.GetRunningAppNames())
                        targets.Add(new AudioTarget { Name = name });
                    break;

                case PickerCategory.Inputs:
                    foreach (var name in _deviceManager.GetAllInputDeviceNames())
                        targets.Add(new AudioTarget { Name = name, IsInputDevice = true });
                    break;

                case PickerCategory.Outputs:
                    foreach (var name in _deviceManager.GetAllOutputDeviceNames())
                        targets.Add(new AudioTarget { Name = name, IsOutputDevice = true });
                    break;
            }

            _activePicker.Items = targets;
        }

        private async void WsReconnectTimer_Tick(object? sender, EventArgs e)
        {
            if (_isClosing || !_wsManager.ShouldAttemptReconnect)
            {
                _timerCoordinator.StopWsReconnect();
                return;
            }

            var settings = _settingsManager.AppSettings;
            _wsManager.Configure(settings.WebSocketHost, settings.WebSocketPort);
            await _wsManager.ConnectAsync();

            if (_wsManager.IsConnected)
                _timerCoordinator.StopWsReconnect();
        }

        private void WsVolumeSyncTimer_Tick(object? sender, EventArgs e)
        {
            if (_isClosing || !_wsManager.IsConnected || !_allowVolumeApplication) return;
            if (_channelControls.Count == 0) return;

            // Suppress entirely while the device is actively sending updates.
            // _lastWsReceiveTime is refreshed on EVERY incoming message AND when
            // the dispatcher callback processes it, so this window stays open for
            // the entire duration of a rapid encoder burst.
            if (DateTime.Now - _lastWsReceiveTime < WsReceiveSuppressWindow) return;

            int count = Math.Min(_channelControls.Count, 5);

            // Get sessions once — reuses _cachedAudioDevice, no new COM object per channel
            var sessions = GetCachedSessions();

            // Read current Windows volumes and sync mute state only.
            // IMPORTANT: We must NEVER send volume values back to the device via
            // SendStateAsync from this timer.  The device uses rotary encoders with
            // no absolute position — it tracks volume internally, seeded by our app
            // on connect.  If we send a volume "correction" here, it RESEEDS the
            // device's internal state, creating a feedback loop:
            //   device sends 100 → Windows rounds to 99 → we send 99 back →
            //   device reseeds to 99 → user hasn't touched encoder but lost 1%.
            // Volume flow is one-way: device → app.  Only mute (binary, no rounding)
            // is safe to sync back because the user may toggle mute in Windows mixer.
            bool anyMuteChanged = false;
            var mutes = new bool[count];

            for (int i = 0; i < count; i++)
            {
                // Never touch the active picker channel from this timer — vol is being
                // used as a scroll wheel and the encoder position is irrelevant to audio.
                if (_activePicker?.ChannelIndex == i)
                {
                    mutes[i] = _lastWsMutes != null && i < _lastWsMutes.Length ? _lastWsMutes[i] : false;
                    continue;
                }

                var ctrl = _channelControls[i];
                var (vol, muted) = ReadWindowsVolumeForChannel(ctrl, sessions);
                // The read covers one target only; a shared slider tracks its targets separately
                if (ctrl.AudioTargets.Count > 1) muted = ctrl.IsMuted;
                mutes[i] = muted;

                // Sync slider UI to reflect external Windows volume changes
                // (e.g. user moved the Windows mixer slider directly).
                // This does NOT re-apply to audio or send anything to the device.
                float windowsLevel = (int)Math.Round(vol * 100f) / 100f;
                if (Math.Abs(ctrl.CurrentVolume - windowsLevel) >= 0.02f)
                    ctrl.SmoothAndSetVolume(windowsLevel, suppressEvent: true, disableSmoothing: true);

                // Track mute changes to send to device (binary — no rounding issue)
                bool baselineMuted = _lastWsMutes != null && i < _lastWsMutes.Length
                    ? _lastWsMutes[i] : ctrl.IsMuted;

                // Guard: if ctrl and device both say "muted" but Windows read-back says "not muted",
                // the mute may not have propagated yet or failed silently — re-apply rather than
                // telling the device to unmute.  This prevents the "mutes then immediately unmutes"
                // race on device-initiated mute presses.
                if (ctrl.IsMuted && !muted && ctrl.IsMuted == baselineMuted)
                {
                    // Re-apply the mute; treat channel as still muted for this tick
                    ApplyVolumeToTargets(ctrl, ctrl.AudioTargets, ctrl.CurrentVolume);
                    muted = true;
                    mutes[i] = true;
                }
                else if (ctrl.IsMuted != muted)
                {
                    ctrl.SetMuted(muted, applyToAudio: false);
                }

                if (muted != baselineMuted)
                    anyMuteChanged = true;
            }

            // Only send mute-state changes to the device (never volumes from this timer)
            if (anyMuteChanged)
            {
                // Build current vol array from device baseline (don't use Windows read-back)
                var vols = new int[count];
                for (int i = 0; i < count; i++)
                {
                    vols[i] = (_wsDeviceAppliedVols != null && i < _wsDeviceAppliedVols.Length)
                        ? _wsDeviceAppliedVols[i]
                        : (_lastWsVols != null && i < _lastWsVols.Length ? _lastWsVols[i] : (int)Math.Round(_channelControls[i].CurrentVolume * 100f));
                }

                _lastWsMutes = mutes;
                _ = _wsManager.SendStateAsync(vols, mutes);
            }

            // ── Detect newly started apps and apply their remembered volume ──────
            // Build a set of currently running session process names for quick lookup.
            if (sessions != null)
            {
                var currentlyRunning = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int s = 0; s < sessions.Count; s++)
                {
                    try
                    {
                        var session = sessions[s];
                        if (session == null) continue;
                        int pid = (int)session.GetProcessID;
                        if (pid == 0 || pid == 4 || pid == 8) continue;
                        string procName = AudioUtilities.GetProcessNameSafely(pid);
                        if (!string.IsNullOrEmpty(procName))
                            currentlyRunning.Add(procName.ToLowerInvariant());
                    }
                    catch { }
                }

                for (int i = 0; i < count; i++)
                {
                    var ctrl = _channelControls[i];
                    if (ctrl.AudioTargets == null) continue;

                    foreach (var target in ctrl.AudioTargets)
                    {
                        if (string.IsNullOrWhiteSpace(target.Name) || target.IsInputDevice || target.IsOutputDevice) continue;
                        string name = target.Name.ToLowerInvariant();
                        if (name == "system" || name == "unmapped" || name == "current") continue;

                        string nameNoExt = System.IO.Path.GetFileNameWithoutExtension(name);

                        // Check if any running session matches this target
                        bool isRunning = currentlyRunning.Contains(name) || currentlyRunning.Contains(nameNoExt) ||
                            currentlyRunning.Any(r => r.Contains(nameNoExt) || nameNoExt.Contains(System.IO.Path.GetFileNameWithoutExtension(r)));

                        if (isRunning && !_knownRunningSessions.Contains(name))
                        {
                            // Newly started app — apply the slider's current volume
                            _knownRunningSessions.Add(name);
                            float level = ctrl.CurrentVolume;
                            Debug.WriteLine($"[WS Sync] New session detected for '{name}', applying vol={level:F2} mute={ctrl.IsMuted}");
                            ApplyVolumeToTargets(ctrl, ctrl.AudioTargets, level);
                        }
                        else if (!isRunning && _knownRunningSessions.Contains(name))
                        {
                            // App stopped — remove from known set
                            _knownRunningSessions.Remove(name);
                        }
                    }
                }
            }

            // Periodically flush last-known volumes to disk
            var now2 = DateTime.Now;
            if (now2 - _lastLkvFlush > LkvFlushInterval)
            {
                _lastLkvFlush = now2;
                _settingsManager.SaveSettings(_settingsManager.AppSettings);
            }
        }

        /// <summary>
        /// Triggers a WebSocket connect/disconnect from the Settings window.
        /// </summary>
        public async void TriggerWebSocketConnect(string host, int port)
        {
            _settingsManager.AppSettings.WebSocketHost = host;
            _settingsManager.AppSettings.WebSocketPort = port;
            _wsManager.Configure(host, port);
            _timerCoordinator.StopWsReconnect();

            if (_wsManager.IsConnected)
            {
                _wsManager.ManualDisconnect();
                UpdateConnectionStatus();
            }
            else
            {
                // Ensure serial is fully stopped before opening the WebSocket connection
                if (_serialManager.IsConnected)
                {
                    _timerCoordinator.StopSerialWatchdog();
                    _timerCoordinator.StopSerialReconnect();
                    _serialManager.ManualDisconnect();
                }

                await _wsManager.ConnectAsync();
                UpdateConnectionStatus();
            }
        }

        private void SetupAutomaticSerialConnection()
        {
            // Clear invalid ports list on startup to give saved port a fresh chance
            // This prevents issues where the Arduino might have been slow to respond in previous session
            _serialManager.ClearInvalidPorts();


            var connectionAttempts = 0;
            const int maxAttempts = 5;
            var attemptTimer = new DispatcherTimer();

            attemptTimer.Tick += (s, e) =>
            {
                connectionAttempts++;
                int baudRate = _settingsManager.AppSettings.BaudRate > 0 ? _settingsManager.AppSettings.BaudRate : 9600;


                if (_serialManager.TryConnectToSavedPort(_settingsManager.AppSettings.PortName, baudRate))
                {

                    attemptTimer.Stop();
                    Dispatcher.BeginInvoke(() => UpdateConnectionStatus(), DispatcherPriority.Background);
                    return;
                }

                if (connectionAttempts >= maxAttempts)
                {

                    attemptTimer.Stop();

                    // Start the auto-reconnect timer since initial attempts failed
                    if (_serialManager.ShouldAttemptReconnect())
                    {
                        _timerCoordinator.StartSerialReconnect();
                    }

                    Dispatcher.BeginInvoke(() => UpdateConnectionStatus(), DispatcherPriority.Background);
                    return;
                }

                // Increase interval for subsequent attempts
                attemptTimer.Interval = TimeSpan.FromSeconds(Math.Min(2 * connectionAttempts, 10));
            };

            // Start first attempt after 2 seconds
            attemptTimer.Interval = TimeSpan.FromSeconds(2);
            attemptTimer.Start();
        }

        private void ShowHideMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (this.IsVisible)
            {
                this.Hide();
            }
            else
            {
                this.Show();
                this.WindowState = WindowState.Normal;
            }
        }

        private void ShowSlidersCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            foreach (var ctrl in _channelControls)
                ctrl.SetMeterVisibility(true);
            SetMeterVisibilityForAll(true);
            SaveSettings();
        }

        private void ShowSlidersCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            foreach (var ctrl in _channelControls)
                ctrl.SetMeterVisibility(false);
            SetMeterVisibilityForAll(false);
            SaveSettings();
        }

        // FIX: Safe overlay display that won't steal focus
        private void ShowVolumeOverlayIfSafe()
        {
            // Only show overlay if:
            // 1. Our main window is already active/focused, OR
            // 2. Overlay is set to always show (no timeout), OR
            // 3. Window is visible and not minimized
            if (this.IsActive ||
                _settingsManager.AppSettings.OverlayTimeoutSeconds == AppSettings.OverlayNoTimeout ||
                (this.IsVisible && this.WindowState != WindowState.Minimized))
            {
                ShowVolumeOverlay();
            }
            else
            {

            }
        }
        private void StartMinimizedCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            _settingsManager.AppSettings.StartMinimized = true;
            SaveSettings();
        }

        private void StartMinimizedCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            _settingsManager.AppSettings.StartMinimized = false;
            SaveSettings();
        }

        private void StartOnBootCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            _systemIntegrationService.EnableStartup();
            _settingsManager.AppSettings.StartOnBoot = true;
            SaveSettings();
        }

        private void StartOnBootCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            _systemIntegrationService.DisableStartup();
            _settingsManager.AppSettings.StartOnBoot = false;
            SaveSettings();
        }

        private void StartSessionCacheUpdater()
        {
            _timerCoordinator.StartSessionCache();
        }

        /// <summary>
        /// Forgets a target's session event handler. With unregister, also stops Windows from
        /// notifying it; skip that when the session is already gone (calling it from inside a
        /// session callback can deadlock).
        /// </summary>
        private void RemoveSessionHandler(string target, bool unregister)
        {
            _registeredHandlers.Remove(target, out var handler);
            if (!_registeredHandlerSessions.Remove(target, out var session) || !unregister || handler == null)
            {
                return;
            }

            try
            {
                session.UnRegisterEventClient(handler);
            }
            catch (Exception)
            {
                // The session may have expired in the meantime; nothing left to unregister
            }
        }

        private void SyncMuteStates()
        {
            if (!_allowVolumeApplication)
            {

                return;
            }

            try
            {
                var audioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = audioDevice.AudioSessionManager.Sessions;

                // Clean up existing handlers. They must be unregistered from Windows too, or every
                // volume change keeps notifying all of the old ones.
                foreach (var target in _registeredHandlers.Keys.ToList())
                {
                    RemoveSessionHandler(target, unregister: true);
                }

                var allMappedApps = GetAllMappedApplications();
                var processDict = new Dictionary<int, string>();
                var sessionsByProcess = new Dictionary<string, AudioSessionControl>(StringComparer.OrdinalIgnoreCase);
                var sessionProcessIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                // Build session map
                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    try
                    {
                        int pid = (int)s.GetProcessID;
                        string procName;

                        if (!processDict.TryGetValue(pid, out procName))
                        {
                            procName = AudioUtilities.GetProcessNameSafely(pid);
                            processDict[pid] = procName;
                        }

                        if (!string.IsNullOrEmpty(procName))
                        {
                            sessionsByProcess[procName] = s;
                            sessionProcessIds[procName] = pid;
                        }
                    }
                    catch (Exception ex)
                    {

                    }
                }

                // Get all unique targets and register handlers
                // Same set CleanupEventHandlers keeps, so cleanup never drops a handler registered here
                var allTargets = SessionHandlerCleanup.MappedApplications(_channelControls.Select(c => c.AudioTargets));

                // Register handlers for each unique target
                foreach (var targetName in allTargets)
                {
                    if (targetName == "system" || targetName == "unmapped") continue;

                    if (sessionsByProcess.TryGetValue(targetName, out var matchedSession))
                    {
                        try
                        {
                            var handler = new DecoupledAudioSessionEventsHandler(this, targetName);
                            matchedSession.RegisterEventClient(handler);
                            _registeredHandlers[targetName] = handler;
                            _registeredHandlerSessions[targetName] = matchedSession;

                        }
                        catch (Exception ex)
                        {

                        }
                    }
                }

                // Apply mute states to all controls
                foreach (var ctrl in _channelControls)
                {
                    var targets = ctrl.AudioTargets;
                    foreach (var target in targets)
                    {
                        if (target.IsInputDevice) continue;

                        if (target.IsOutputDevice)
                        {
                            var device = _deviceManager.GetOutputDevice(target.Name);
                            if (device != null)
                            {
                                bool isMuted = device.AudioEndpointVolume.Mute;
                                ctrl.ApplyExternalMute(target, isMuted);
                            }
                            continue;
                        }

                        string targetName = target.Name?.Trim().ToLower();
                        if (string.IsNullOrEmpty(targetName)) continue;

                        if (targetName == "system")
                        {
                            bool isMuted = audioDevice.AudioEndpointVolume.Mute;
                            ctrl.ApplyExternalMute(target, isMuted);
                        }
                        else if (targetName == "unmapped")
                        {
                            var mappedApps = GetAllMappedApplications();
                            mappedApps.Remove("unmapped");
                            var excludedApps = _settingsManager.AppSettings?.ExcludedFromUnmapped;
                            _audioService.ApplyMuteStateToUnmappedApplications(ctrl.IsTargetMuted(target), mappedApps, excludedApps);
                            // In SyncMuteStates we only care about mute; don't touch meters here.
                            // Leave meter updates to UpdateMeters().
                        }
                        else
                        {
                            if (sessionsByProcess.TryGetValue(targetName, out var matchedSession))
                            {
                                try
                                {
                                    bool isMuted = matchedSession.SimpleAudioVolume.Mute;
                                    ctrl.ApplyExternalMute(target, isMuted);
                                }
                                catch (ArgumentException) { }
                            }
                        }
                    }
                }

                _hasSyncedMuteStates = true;

            }
            catch (Exception ex)
            {

            }
        }

        private void ThemeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || ThemeSelector.SelectedItem is not ThemeOption selectedTheme)
                return;

            try
            {
                // Remove existing theme dictionaries
                var themesToRemove = Application.Current.Resources.MergedDictionaries
                    .Where(d => d.Source != null && d.Source.OriginalString.Contains("/Themes/") && d.Source.OriginalString.EndsWith("Theme.xaml"))
                    .ToList();

                foreach (var theme in themesToRemove)
                {
                    Application.Current.Resources.MergedDictionaries.Remove(theme);
                }

                // Add the new theme (insert before Styles.xaml)
                var newTheme = new ResourceDictionary { Source = new Uri(selectedTheme.ThemeFile, UriKind.Relative) };
                var stylesIndex = Application.Current.Resources.MergedDictionaries
                    .Select((d, i) => new { Dict = d, Index = i })
                    .FirstOrDefault(x => x.Dict.Source?.OriginalString.Contains("Styles.xaml") == true);

                if (stylesIndex != null)
                {
                    Application.Current.Resources.MergedDictionaries.Insert(stylesIndex.Index, newTheme);
                }
                else
                {
                    Application.Current.Resources.MergedDictionaries.Add(newTheme);
                }

                // Save theme preference
                _settingsManager.AppSettings.SelectedTheme = selectedTheme.Name;
                SaveSettings();


            }
            catch (Exception ex)
            {

            }
        }

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;

            // Do not start a drag when clicking interactive controls
            if (IsInteractiveElement(e.OriginalSource as DependencyObject)) return;

            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }

            try { DragMove(); } catch { }
        }
        private void ToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            isDarkTheme = !isDarkTheme;
            string theme = isDarkTheme ? "Dark" : "Light";
            ApplyTheme(theme);

            // Force immediate UI refresh
            Dispatcher.Invoke(() =>
            {
                foreach (var control in _channelControls)
                {
                    control.TargetTextBox.ClearValue(TextBox.ForegroundProperty);
                    control.InvalidateVisual();
                }

                this.InvalidateVisual();
                this.UpdateLayout();
            }, DispatcherPriority.Render);

            SaveSettings();
        }

        /// <summary>
        /// Updates the button indicator UI based on configured button mappings.
        /// Buttons are auto-detected from serial data (10000/10001 values).
        /// </summary>
        private void UpdateButtonIndicators()
        {
            // OPTIMIZATION: Execute directly if on UI thread, otherwise dispatch
            if (Dispatcher.CheckAccess())
            {
                UpdateButtonIndicatorsCore();
            }
            else
            {
                Dispatcher.BeginInvoke(UpdateButtonIndicatorsCore);
            }
        }

        /// <summary>
        /// Core implementation for updating button indicators.
        /// Must be called on UI thread.
        /// </summary>
        private void UpdateButtonIndicatorsCore()
        {
            try
            {
                var settings = _settingsManager.AppSettings;

                _buttonIndicators.Clear();

                // Show indicators for all configured button mappings
                if (settings?.ButtonMappings != null && settings.ButtonMappings.Count > 0)
                {
                    foreach (var mapping in settings.ButtonMappings.Where(m => m.HasAnything).OrderBy(m => m.ButtonIndex))
                    {
                        // For mute buttons, initialize indicator to show current mute state
                        bool initialState = false;
                        bool isMuteAction = IsLatchedIndicator(mapping) &&
                                            mapping.Action is ButtonAction.MuteChannel or ButtonAction.GlobalMute;

                        if (isMuteAction)
                        {
                            if (mapping.Action == ButtonAction.MuteChannel &&
                                mapping.TargetChannelIndex >= 0 &&
                                mapping.TargetChannelIndex < _channelControls.Count)
                            {
                                initialState = _channelControls[mapping.TargetChannelIndex].IsMuted;
                            }
                            else if (mapping.Action == ButtonAction.GlobalMute)
                            {
                                initialState = _channelControls.Any(c => c.IsMuted);
                            }
                        }

                        var indicator = new ButtonIndicatorViewModel
                        {
                            ButtonIndex = mapping.ButtonIndex,
                            Action = mapping.Action,
                            ActionText = GetButtonActionText(mapping),
                            Icon = GetButtonActionIcon(mapping.IsAssigned ? mapping.Action : mapping.HasLongPress ? mapping.LongPress.Action : mapping.DoublePress?.Action ?? ButtonAction.None),
                            ToolTip = GetButtonActionTooltip(mapping),
                            IsPressed = initialState
                        };

                        _buttonIndicators.Add(indicator);
                    }

                    // Set ItemsSource only if not already set (first time initialization)
                    if (ButtonIndicatorsList.ItemsSource == null)
                    {
                        ButtonIndicatorsList.ItemsSource = _buttonIndicators;

                    }

                    ButtonIndicatorsPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    ButtonIndicatorsPanel.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {

            }
        }

        private void UpdateConnectionStatus()
        {
            // Ensure we're on the UI thread
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => UpdateConnectionStatus(), DispatcherPriority.Background);
                return;
            }

            string statusText;
            Brush statusColor;

            if (_settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket)
            {
                if (_wsManager.IsConnected)
                {
                    statusText = $"Connected (WS {_settingsManager.AppSettings.WebSocketHost})";
                    statusColor = Brushes.Green;
                }
                else if (_wsManager.ShouldAttemptReconnect)
                {
                    statusText = "WebSocket disconnected - Reconnecting...";
                    statusColor = Brushes.Orange;
                }
                else
                {
                    statusText = "WebSocket disconnected";
                    statusColor = Brushes.Red;
                }
                ConnectButton.Content = _wsManager.IsConnected ? "Disconnect" : "Connect";
            }
            else
            {
                if (_serialManager.IsConnected)
                {
                    if (_serialManager.IsProtocolValidated)
                    {
                        statusText = $"Connected to {_serialManager.CurrentPort}";
                        statusColor = Brushes.Green;
                    }
                    else
                    {
                        statusText = $"Verifying {_serialManager.CurrentPort}...";
                        statusColor = Brushes.Orange;
                    }
                }
                else if (_serialManager.ShouldAttemptReconnect())
                {
                    statusText = "Disconnected - Reconnecting...";
                    statusColor = Brushes.Orange;
                }
                else
                {
                    statusText = "Disconnected";
                    statusColor = Brushes.Red;
                }
                ConnectButton.Content = _serialManager.IsConnected ? "Disconnect" : "Connect";
            }

            ConnectionStatus.Text = statusText;
            ConnectionStatus.Foreground = statusColor;
            ConnectButton.IsEnabled = true;
        }

        private void UpdateMeters(object? sender, EventArgs e)
        {
            if (_isClosing) return;

            bool wsVuNeeded = _settingsManager.AppSettings.ConnectionMode == ConnectionMode.WebSocket && _wsManager.IsConnected;
            if (!_metersEnabled && !wsVuNeeded) return;

            const float visualGain = 1.5f;
            const float systemCalibrationFactor = 2.0f;

            try
            {
                // Cache audio device but refresh more often for responsiveness
                if (_cachedAudioDevice == null ||
                    (DateTime.Now - _lastDeviceCacheTime) > TimeSpan.FromSeconds(2))
                {
                    _cachedAudioDevice = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    _lastDeviceCacheTime = DateTime.Now;
                }

                if (_cachedAudioDevice == null)
                    return;

                // Get sessions frequently for real-time response
                SessionCollection sessions = null;
                if ((DateTime.Now - _lastMeterSessionRefresh).TotalMilliseconds > 50)
                {
                    sessions = _cachedAudioDevice.AudioSessionManager.Sessions;
                    _cachedSessionsForMeters = sessions;
                    _lastMeterSessionRefresh = DateTime.Now;
                }
                else
                {
                    sessions = _cachedSessionsForMeters;
                }

                if (sessions == null) return;

                foreach (var ctrl in _channelControls)
                {
                    try
                    {
                        var targets = ctrl.AudioTargets;
                        if (targets.Count == 0)
                        {
                            ctrl.UpdateAudioMeter(0);
                            continue;
                        }

                        foreach (var target in targets)
                        {
                            try
                            {
                                if (target.IsInputDevice)
                                {
                                    if (_deviceManager.TryGetInputPeak(target.Name, out var peak, out var muted))
                                    {
                                        if (peak > 0.01f)
                                        {
                                            ctrl.UpdateAudioMeter(peak * visualGain);
                                        }
                                        else
                                        {
                                            ctrl.UpdateAudioMeter(0);
                                        }
                                    }
                                }
                                else if (target.IsOutputDevice)
                                {
                                    if (_deviceManager.TryGetOutputPeak(target.Name, out var peak, out var muted))
                                    {
                                        if (peak > 0.01f)
                                        {
                                            ctrl.UpdateAudioMeter(peak * visualGain);
                                        }
                                        else
                                        {
                                            ctrl.UpdateAudioMeter(0);
                                        }
                                    }
                                }
                                else if (string.Equals(target.Name, "system", StringComparison.OrdinalIgnoreCase))
                                {
                                    float peak = _cachedAudioDevice.AudioMeterInformation.MasterPeakValue;
                                    float systemVol = _cachedAudioDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                                    peak *= systemVol * systemCalibrationFactor;

                                    ctrl.UpdateAudioMeter(peak > 0 ? peak * visualGain : 0);
                                }
                                else if (string.Equals(target.Name, "current", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Get the currently focused application
                                    string currentFocusTarget = AudioUtilities.GetCurrentFocusTarget();
                                    if (!string.IsNullOrEmpty(currentFocusTarget))
                                    {
                                        AudioSessionControl? matchingSession = FindSessionOptimized(sessions, currentFocusTarget.ToLowerInvariant());

                                        if (matchingSession != null)
                                        {
                                            try
                                            {
                                                float peak = matchingSession.AudioMeterInformation.MasterPeakValue;
                                                ctrl.UpdateAudioMeter(peak > 0 ? peak * visualGain : 0);
                                            }
                                            catch (ArgumentException) { }
                                        }
                                    }
                                }
                                else if (string.Equals(target.Name, "unmapped", StringComparison.OrdinalIgnoreCase))
                                {
                                    var mappedApps = GetAllMappedApplications();
                                    mappedApps.Remove("unmapped");

                                    float unmappedPeak = GetUnmappedApplicationsPeakLevelOptimized(mappedApps, sessions);
                                    ctrl.UpdateAudioMeter(unmappedPeak > 0 ? unmappedPeak * visualGain : 0);
                                }
                                else
                                {
                                    AudioSessionControl? matchingSession = FindSessionOptimized(sessions, target.Name.ToLowerInvariant());

                                    if (matchingSession != null)
                                    {
                                        try
                                        {
                                            float peak = matchingSession.AudioMeterInformation.MasterPeakValue;
                                            ctrl.UpdateAudioMeter(peak > 0 ? peak * visualGain : 0);
                                        }
                                        catch (ArgumentException) { }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {

                            }
                        }
                    }
                    catch (Exception ex)
                    {

                        ctrl.UpdateAudioMeter(0);
                    }
                }

                // Send freshly-computed VU levels to OledDeej device (~10Hz, not 40Hz)
                if (wsVuNeeded)
                {
                    var now = DateTime.Now;
                    if (now - _lastWsVuSend >= WsVuInterval)
                    {
                        _lastWsVuSend = now;
                        var vuLevels = _channelControls.Take(5).Select(c => c.MeterLevel).ToArray();
                        _ = _wsManager.SendVuAsync(vuLevels);
                    }
                }
            }
            catch (Exception ex)
            {

            }
        }

        /// <summary>
        /// Updates mute button indicators to reflect current channel mute states.
        /// Optimized to avoid unnecessary dispatcher calls and only update when state actually changes.
        /// </summary>
        private void UpdateMuteButtonIndicators()
        {
            // OPTIMIZATION: If already on UI thread, execute directly to avoid creating
            // additional dispatcher operations (which can accumulate handles over time)
            if (Dispatcher.CheckAccess())
            {
                UpdateMuteButtonIndicatorsCore();
            }
            else
            {
                Dispatcher.BeginInvoke(UpdateMuteButtonIndicatorsCore);
            }
        }

        /// <summary>
        /// Core implementation for updating mute button indicators.
        /// Must be called on UI thread.
        /// </summary>
        private void UpdateMuteButtonIndicatorsCore()
        {
            try
            {
                var settings = _settingsManager.AppSettings;
                if (settings?.ButtonMappings == null) return;

                foreach (var mapping in settings.ButtonMappings)
                {
                    bool isMuteAction = IsLatchedIndicator(mapping) &&
                                        mapping.Action is ButtonAction.MuteChannel or ButtonAction.GlobalMute;

                    if (!isMuteAction) continue;

                    var indicator = _buttonIndicators.FirstOrDefault(b => b.ButtonIndex == mapping.ButtonIndex);
                    if (indicator == null) continue;

                    bool muteState = false;

                    if (mapping.Action == ButtonAction.MuteChannel &&
                        mapping.TargetChannelIndex >= 0 &&
                        mapping.TargetChannelIndex < _channelControls.Count)
                    {
                        muteState = _channelControls[mapping.TargetChannelIndex].IsMuted;
                    }
                    else if (mapping.Action == ButtonAction.GlobalMute)
                    {
                        muteState = _channelControls.Any(c => c.IsMuted);
                    }

                    // OPTIMIZATION: Only update if state actually changed to avoid
                    // triggering unnecessary PropertyChanged events and binding updates
                    if (indicator.IsPressed != muteState)
                    {
                        indicator.IsPressed = muteState;
                    }
                }
            }
            catch (Exception ex)
            {

            }
        }

        private void UpdateSessionCache()
        {
            var defaultDevice = new MMDeviceEnumerator()
                .GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            _audioDevice = defaultDevice;

            var sessions = defaultDevice.AudioSessionManager.Sessions;
            int batchSize = Math.Min(sessions.Count, 15);

            for (int i = 0; i < batchSize; i++)
            {
                var session = sessions[i];
                try
                {
                    if (session == null) continue;

                    int processId = (int)session.GetProcessID;
                    string processName = AudioUtilities.GetProcessNameSafely(processId);

                    if (!string.IsNullOrEmpty(processName))
                    {
                        UpdateSessionCacheEntry(session, processName, processId);
                    }
                }
                catch (ArgumentException) { }
                catch (Exception ex)
                {

                }
            }
        }

        private void UpdateSessionCacheEntry(AudioSessionControl session, string processName, int processId)
        {
            try
            {
                string sessionId = session.GetSessionIdentifier?.ToLowerInvariant() ?? "";
                string instanceId = session.GetSessionInstanceIdentifier?.ToLowerInvariant() ?? "";

                bool found = false;
                for (int i = 0; i < _sessionIdCache.Count; i++)
                {
                    if (_sessionIdCache[i].sessionId == sessionId && _sessionIdCache[i].instanceId == instanceId)
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    _sessionIdCache.Add((session, sessionId, instanceId));
                }
            }
            catch (Exception ex)
            {

            }
        }

        private void UseExponentialVolumeCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            _useExponentialVolume = true;
            SaveSettings();
        }

        private void UseExponentialVolumeCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            _useExponentialVolume = false;
            SaveSettings();
        }

        #endregion Private Methods

        #region Public Classes

        public class DecoupledAudioSessionEventsHandler : IAudioSessionEventsHandler
        {
            #region Private Fields

            private readonly MainWindow _mainWindow;
            private readonly string _targetName;

            #endregion Private Fields

            #region Public Constructors

            public DecoupledAudioSessionEventsHandler(MainWindow mainWindow, string targetName)
            {
                _mainWindow = mainWindow;
                _targetName = targetName;
            }

            #endregion Public Constructors

            #region Public Methods

            public void OnChannelVolumeChanged(uint channelCount, nint newVolumes, uint channelIndex)
            { }

            public void OnDisplayNameChanged(string displayName)
            { }

            public void OnGroupingParamChanged(ref Guid groupingId)
            { }

            public void OnIconPathChanged(string iconPath)
            { }

            // These run on a Windows Audio notification thread. Queue the work instead of waiting
            // for the UI thread: a blocked callback holds up Audiosrv's notification delivery while
            // the UI thread itself may be waiting on a volume call into Audiosrv. Send priority keeps
            // the order Dispatcher.Invoke had: a report runs ahead of queued slider and button work,
            // so it can't land after (and undo) a mute that was queued behind it.
            public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    _mainWindow.HandleSessionDisconnected(_targetName);
                }, DispatcherPriority.Send);
            }

            public void OnSimpleVolumeChanged(float volume, bool mute)
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    var control = _mainWindow.FindControlForTarget(_targetName);
                    control?.ApplyExternalMute(_targetName, mute);
                }, DispatcherPriority.Send);
            }

            public void OnStateChanged(AudioSessionState state)
            {
                if (state == AudioSessionState.AudioSessionStateExpired)
                {
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        var control = _mainWindow.FindControlForTarget(_targetName);
                        control?.HandleSessionExpired();
                    }, DispatcherPriority.Send);
                }
            }

            public void OnVolumeChanged(float volume, bool mute)
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    var control = _mainWindow.FindControlForTarget(_targetName);
                    control?.ApplyExternalMute(_targetName, mute);
                }, DispatcherPriority.Send);
            }

            #endregion Public Methods
        }

        #endregion Public Classes
    }

    internal static class IconHandler
    {
        #region Private Properties

        private static string IconPath => Path.Combine(AppContext.BaseDirectory, "icon.ico");

        #endregion Private Properties

        #region Public Methods

        public static void AddIconToRemovePrograms(string productName)
        {
            try
            {
                if (File.Exists(IconPath))
                {
                    var uninstallKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall", writable: true);
                    if (uninstallKey != null)
                    {
                        foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                        {
                            using (var subKey = uninstallKey.OpenSubKey(subKeyName, writable: true))
                            {
                                if (subKey == null) continue;

                                var displayName = subKey.GetValue("DisplayName") as string;
                                if (string.Equals(displayName, productName, StringComparison.OrdinalIgnoreCase))
                                {
                                    subKey.SetValue("DisplayIcon", IconPath);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error setting uninstall icon: {ex.Message}");
            }
        }

        #endregion Public Methods
    }
}