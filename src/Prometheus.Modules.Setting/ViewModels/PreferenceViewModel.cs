#nullable enable

using Prism.Commands;
using Prism.Events;
using Prometheus.Core;
using Prometheus.Core.Events;
using Prometheus.Core.Models;
using Prometheus.Services.Interfaces;
using Prometheus.Services.Interfaces.Client;
using Prometheus.Services.Interfaces.Updates;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace Prometheus.Modules.Setting.ViewModels
{
    public class PreferenceViewModel : TabItemViewModelBase
    {
        private readonly IGameAutomationSettings _automationSettings;
        private readonly IMatchService _matchService;
        private readonly ILogHistoryService _logHistory;
        private readonly ILoggingControlService _loggingControl;
        private readonly IUpdateService _updateService;
        private readonly IApplicationPreferenceSettings _preferenceSettings;

        private bool _operationBusy;
        private bool _destroyed;
        private bool _retryInstall;
        private CancellationTokenSource? _downloadCancellation;
        private string? _operationErrorKey;

        protected override string TitleResourceKey { get; set; } = "Setting.Personalization";

        public PreferenceViewModel(
            IEventAggregator eventAggregator,
            IResourceService resourceService,
            IGameAutomationSettings automationSettings,
            IMatchService matchService,
            ILogHistoryService logHistory,
            ILoggingControlService loggingControl,
            IUpdateService updateService,
            IApplicationPreferenceSettings preferenceSettings)
            : base(eventAggregator, resourceService)
        {
            _automationSettings = automationSettings;
            _matchService = matchService;
            _logHistory = logHistory;
            _loggingControl = loggingControl;
            _updateService = updateService;
            _preferenceSettings = preferenceSettings;

            _selectedLanguageIndex = preferenceSettings.LanguageIndex
                ?? ApplicationPreferenceDefaults.ResolveLanguageIndex(
                    CultureInfo.CurrentUICulture);
            _selectedThemeIndex = preferenceSettings.ThemeIndex
                ?? (int)resourceService.GetSystemThemeMode();
            _connectionState = matchService.Current?.ConnectionState ?? ConnectionState.Disconnected;
            _logCount = loggingControl.IsEnabled ? logHistory.GetSnapshot().Count : 0;

            ApplicationVersion = GetApplicationVersion();
            LogCapacity = logHistory.Capacity;
            RefreshConnectionStatus();
            RefreshUpdateState();
            CheckForUpdatesCommand = new DelegateCommand(CheckForUpdates,
                () => !IsUpdateBusy);

            CancelUpdateCommand = new DelegateCommand(() => _downloadCancellation?.Cancel(),
                () => CanCancelUpdate);
            OpenReleasePageCommand = new DelegateCommand(() => _updateService.OpenReleasePage());

            automationSettings.Changed += HandleAutomationChanged;
            matchService.SnapshotChanged += HandleSnapshotChanged;
            logHistory.EntryLogged += HandleLogChanged;
            logHistory.Cleared += HandleLogChanged;
            loggingControl.EnabledChanged += HandleLoggingEnabledChanged;
            updateService.StateChanged += HandleUpdateStateChanged;
            EventAggregator.GetEvent<LanguageSwitchedEvent>().Subscribe(RefreshConnectionStatus);
            EventAggregator.GetEvent<LanguageSwitchedEvent>().Subscribe(RefreshUpdateState);
        }

        private int _selectedLanguageIndex;
        public int SelectedLanguageIndex
        {
            get => _selectedLanguageIndex;
            set
            {
                if (value is < 0 or > 1 || !SetProperty(ref _selectedLanguageIndex, value))
                {
                    return;
                }

                ResourceService.SwitchLanguage(value);
                _preferenceSettings.SaveLanguageIndex(value);
                EventAggregator.GetEvent<LanguageSwitchedEvent>().Publish();
            }
        }

        private int _selectedThemeIndex;
        public int SelectedThemeIndex
        {
            get => _selectedThemeIndex;
            set
            {
                if (!Enum.IsDefined((ApplicationThemeMode)value)
                    || !SetProperty(ref _selectedThemeIndex, value))
                {
                    return;
                }

                ResourceService.SwitchTheme(value);
                _preferenceSettings.SaveThemeIndex(value);
            }
        }

        public bool AutoAccept
        {
            get => _automationSettings.AutoAcceptReadyCheck;
            set
            {
                if (_automationSettings.AutoAcceptReadyCheck == value)
                {
                    return;
                }

                _automationSettings.AutoAcceptReadyCheck = value;
                RaisePropertyChanged();
            }
        }

        public bool AutoReconnect
        {
            get => _automationSettings.AutoReconnect;
            set
            {
                if (_automationSettings.AutoReconnect == value)
                {
                    return;
                }

                _automationSettings.AutoReconnect = value;
                RaisePropertyChanged();
            }
        }

        private ConnectionState _connectionState;
        public ConnectionState ConnectionState
        {
            get => _connectionState;
            private set
            {
                if (SetProperty(ref _connectionState, value))
                {
                    RefreshConnectionStatus();
                }
            }
        }

        private string _connectionStatus;
        public string ConnectionStatus
        {
            get => _connectionStatus;
            private set => SetProperty(ref _connectionStatus, value);
        }

        private int _logCount;
        public int LogCount
        {
            get => _logCount;
            private set => SetProperty(ref _logCount, value);
        }

        public int LogCapacity { get; }

        public bool LoggingEnabled
        {
            get => _loggingControl.IsEnabled;
            set
            {
                if (_loggingControl.IsEnabled != value)
                {
                    _loggingControl.SetEnabled(value);
                }
            }
        }

        public string ApplicationVersion { get; }

        public DelegateCommand CheckForUpdatesCommand { get; }
        public DelegateCommand CancelUpdateCommand { get; }
        public DelegateCommand OpenReleasePageCommand { get; }
        public bool CanCancelUpdate => !_destroyed && _downloadCancellation is not null
            && _updateService.State != UpdateState.Installing;
        public bool HasUpdateError => !string.IsNullOrWhiteSpace(UpdateErrorMessage);
        public bool HasUpdateDetails => _updateService.AvailableUpdate is not null;
        public string TargetVersion => _updateService.AvailableUpdate?.Version ?? string.Empty;
        public double UpdateProgress => Math.Clamp(_updateService.Progress, 0, 1);
        public bool ShowUpdateProgress => _updateService.State is UpdateState.Downloading or UpdateState.Verifying;
        public string DownloadType => ResourceService.FindResource<string>(
            _updateService.AvailableUpdate?.IsMsi == true ? "Update.Type.Installer"
            : _updateService.AvailableUpdate?.IsIncremental == true ? "Update.Type.Incremental" : "Update.Type.Full");

        private string _updateActionText = string.Empty;
        public string UpdateActionText
        {
            get => _updateActionText;
            private set => SetProperty(ref _updateActionText, value);
        }

        private string _updateStatus = string.Empty;
        public string UpdateStatus
        {
            get => _updateStatus;
            private set => SetProperty(ref _updateStatus, value);
        }

        private string? _updateErrorMessage;
        public string? UpdateErrorMessage
        {
            get => _updateErrorMessage;
            private set => SetProperty(ref _updateErrorMessage, value);
        }

        private bool _isUpdateBusy;
        public bool IsUpdateBusy
        {
            get => _isUpdateBusy;
            private set
            {
                if (SetProperty(ref _isUpdateBusy, value))
                {
                    CheckForUpdatesCommand?.RaiseCanExecuteChanged();
                }
            }
        }

        public override void Destroy()
        {
            _destroyed = true;
            _downloadCancellation?.Cancel();
            _automationSettings.Changed -= HandleAutomationChanged;
            _matchService.SnapshotChanged -= HandleSnapshotChanged;
            _logHistory.EntryLogged -= HandleLogChanged;
            _logHistory.Cleared -= HandleLogChanged;
            _loggingControl.EnabledChanged -= HandleLoggingEnabledChanged;
            _updateService.StateChanged -= HandleUpdateStateChanged;
            EventAggregator.GetEvent<LanguageSwitchedEvent>().Unsubscribe(RefreshConnectionStatus);
            EventAggregator.GetEvent<LanguageSwitchedEvent>().Unsubscribe(RefreshUpdateState);
            base.Destroy();
        }

        private void HandleAutomationChanged(object sender, EventArgs e)
        {
            Dispatch(() =>
            {
                RaisePropertyChanged(nameof(AutoAccept));
                RaisePropertyChanged(nameof(AutoReconnect));
            });
        }

        private void HandleSnapshotChanged(object sender, LiveMatchSnapshotChangedEventArgs args)
        {
            Dispatch(() => ConnectionState = args.Snapshot.ConnectionState);
        }

        private void HandleLogChanged(object sender, EventArgs args)
        {
            Dispatch(() => LogCount = _loggingControl.IsEnabled
                ? _logHistory.GetSnapshot().Count
                : 0);
        }

        private void HandleLoggingEnabledChanged(object? sender, EventArgs args)
        {
            Dispatch(() =>
            {
                RaisePropertyChanged(nameof(LoggingEnabled));
                LogCount = _loggingControl.IsEnabled ? _logHistory.GetSnapshot().Count : 0;
            });
        }

        private void HandleUpdateStateChanged(object sender, UpdateStateChangedEventArgs args)
        {
            Dispatch(RefreshUpdateState);
        }

        private async void CheckForUpdates()
        {
            if (_destroyed || IsUpdateBusy)
            {
                return;
            }

            _operationBusy = true;
            _operationErrorKey = null;
            var install = _updateService.State == UpdateState.ReadyToInstall || _retryInstall;
            var download = !install && _updateService.AvailableUpdate is not null;
            _retryInstall = false;
            if (download)
            {
                _downloadCancellation = new CancellationTokenSource();
            }
            RefreshUpdateState();
            try
            {
                if (install)
                {
                    await _updateService.InstallAsync();
                    if (!_destroyed && _updateService.State == UpdateState.Installing)
                    {
                        EventAggregator.GetEvent<ApplicationExitRequestedEvent>().Publish();
                    }
                    else
                    {
                        _retryInstall = true;
                        _operationErrorKey = "Update.Error.Install";
                    }
                }
                else if (download)
                {
                    await _updateService.DownloadAsync(_downloadCancellation!.Token);
                }
                else
                {
                    await _updateService.CheckAsync(true);
                }
            }
            catch (OperationCanceledException) when (_downloadCancellation?.IsCancellationRequested == true)
            {
                _operationErrorKey = "Update.Status.Cancelled";
            }
            catch (Exception)
            {
                _retryInstall = install;
                _operationErrorKey = !string.IsNullOrWhiteSpace(_updateService.ErrorMessage) ? null
                    : install ? "Update.Error.Install" : download ? "Update.Error.Download" : "Update.Error.Check";
            }
            finally
            {
                _downloadCancellation?.Dispose();
                _downloadCancellation = null;
                _operationBusy = false;
                if (!_destroyed)
                {
                    RefreshUpdateState();
                }
            }
        }

        private string? LocalizeUpdateError(string? error)
        {
            if (string.IsNullOrWhiteSpace(error) || !error.StartsWith("Update.Error.", StringComparison.Ordinal))
            {
                return error;
            }
            try
            {
                return ResourceService.FindResource<string>(error) ?? error;
            }
            catch (Exception)
            {
                return ResourceService.FindResource<string>("Update.Status.Failed");
            }
        }

        private void RefreshUpdateState()
        {
            if (_destroyed)
            {
                return;
            }
            var state = _updateService.State;
            IsUpdateBusy = _operationBusy || state is UpdateState.Checking
                or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing;
            UpdateErrorMessage = _operationErrorKey is not null
                ? ResourceService.FindResource<string>(_operationErrorKey)
                : LocalizeUpdateError(_updateService.ErrorMessage);
            RaisePropertyChanged(nameof(HasUpdateError));
            RaisePropertyChanged(nameof(HasUpdateDetails));
            RaisePropertyChanged(nameof(TargetVersion));
            RaisePropertyChanged(nameof(DownloadType));
            RaisePropertyChanged(nameof(UpdateProgress));
            RaisePropertyChanged(nameof(ShowUpdateProgress));
            RaisePropertyChanged(nameof(CanCancelUpdate));
            CancelUpdateCommand?.RaiseCanExecuteChanged();
            var key = state switch
            {
                UpdateState.Checking => "Update.Status.Checking",
                UpdateState.UpToDate => "Update.Status.UpToDate",
                UpdateState.Available => "Update.Status.Available",
                UpdateState.Downloading => "Update.Status.Downloading",
                UpdateState.Verifying => "Update.Status.Verifying",
                UpdateState.ReadyToInstall => "Update.Status.Ready",
                UpdateState.Installing => "Update.Status.Installing",
                UpdateState.Failed => "Update.Status.Failed",
                _ => "Update.Status.Idle"
            };
            UpdateStatus = ResourceService.FindResource<string>(key);
            UpdateActionText = ResourceService.FindResource<string>(
                state == UpdateState.ReadyToInstall || _retryInstall ? "Update.Settings.Restart"
                    : _updateService.AvailableUpdate is null ? "Update.Settings.Check" : "Update.Settings.Download");
        }

        private void RefreshConnectionStatus()
        {
            var key = ConnectionState switch
            {
                ConnectionState.Connected => "Setting.Connection.Connected",
                ConnectionState.Connecting => "Setting.Connection.Connecting",
                ConnectionState.Reconnecting => "Setting.Connection.Reconnecting",
                ConnectionState.Stopping => "Setting.Connection.Stopping",
                ConnectionState.Error => "Setting.Connection.Error",
                _ => "Setting.Connection.Disconnected"
            };

            ConnectionStatus = ResourceService.FindResource<string>(key);
        }

        private static string GetApplicationVersion()
        {
            var assembly = Assembly.GetEntryAssembly();
            var informationalVersion = assembly?
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            if (!string.IsNullOrWhiteSpace(informationalVersion))
            {
                return informationalVersion.Split('+')[0];
            }

            return assembly?.GetName().Version?.ToString(3) ?? "1.0.0";
        }

        private void Dispatch(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                if (!_destroyed) action();
                return;
            }

            dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (!_destroyed) action(); });
        }
    }
}
