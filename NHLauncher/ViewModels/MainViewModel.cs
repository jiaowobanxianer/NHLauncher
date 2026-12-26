using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Shared;
using LauncherHotupdate.Core;
using NHLauncher.Other;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using static System.IO.Path;

namespace NHLauncher.ViewModels
{
    public partial class MainViewModel : ViewModelBase
    {
        public enum LauncherButtonState
        {
            Download,
            Resume,
            Launch,
            Update,
            RequiredUpdate,
            RestoreStable,
            OfflineLaunch,
            Checking,
            Retry
        }

        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanLaunchPrevious), nameof(ShowCheckUpdate))]
        private LauncherButtonState currentButtonState;
        public bool CanLaunchPrevious => CurrentButtonState == LauncherButtonState.Update && !Downloading;
        [ObservableProperty] private Bitmap? imgAvatar;
        [ObservableProperty] private int downloadProgress;
        [ObservableProperty] private string downloadText = "开始下载";
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanQueueSelected))] private int currentSettingIndex = -1;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanLaunchPrevious), nameof(CanQueueSelected), nameof(ShowCheckUpdate))]
        private bool downloading;
        private bool _loggingOut;
        public bool ShowCheckUpdate => !Downloading && !CanLaunchPrevious;
        [ObservableProperty] private bool uninstalling;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UninstallPromptVisible), nameof(UninstallDescription))]
        private LauncherSettingWrapper? pendingUninstall;
        public bool UninstallPromptVisible => PendingUninstall != null;
        public string UninstallDescription => PendingUninstall is { } item
            ? $"确认卸载 {item.ProjectId}？{Environment.NewLine}{item.Setting.LocalPath}"
            : string.Empty;
        [ObservableProperty] private bool cancelPending;
        [ObservableProperty] private string? title = "NHLauncher";
        [ObservableProperty] private bool hasListing;
        [ObservableProperty] private string listingText = "";
        [ObservableProperty] private string listingHeadline = "";
        [ObservableProperty] private string? userName;
        [ObservableProperty] private bool isLoggedIn;
        [ObservableProperty] private string activationCode = "";
        [ObservableProperty] private string redemptionStatus = "";
        [ObservableProperty] private bool redeeming;
        [ObservableProperty] private bool launcherButtonEnabled;
        private int _checkVersion;
        private int _sessionVersion;
        private ProgressReport? _activeProgress;
        private CancellationTokenSource? _downloadCancellation;
        public ObservableCollection<string> LogMessages { get; } = new();
        public ObservableCollection<LauncherSettingWrapper> Settings { get; } = new ObservableCollection<LauncherSettingWrapper>();

        public event Action<string>? OnError;
        public event Action? OnStart;

        private readonly UserControl? owner;
        private LoginWindow? _loginWindow;
        private SettingWindow? currrentSettingWindow = null;
        private readonly LauncherUpdateManager manager;
        public MainViewModel(UserControl? owner) : this(owner, new LauncherUpdateManager()) { }

        public MainViewModel(UserControl? owner, LauncherUpdateManager manager)
        {
            this.owner = owner;
            this.manager = manager;
            DownloadQueue = new ReadOnlyObservableCollection<DownloadJob>(_waiting);
            _waiting.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CanQueueSelected));
            Settings.CollectionChanged += (_, change) =>
            {
                if (change.OldItems == null) return;
                foreach (LauncherSettingWrapper removed in change.OldItems)
                    removed.ReleaseIcon();
            };
            Dispatcher.UIThread.InvokeAsync(InitLogin);
            OnError += msg => LogMessages.Add(msg);
        }

        private IEnumerable<LauncherSettingWrapper> ConvertSetting(List<LauncherSetting> settings)
            => settings.ConvertAll(x => new LauncherSettingWrapper(SelectSetting, DeleteSetting, ModifySetting, RepairSetting, OpenFolder, RequestUninstall, x));

        private bool TryGetCurrentSetting(out LauncherSettingWrapper setting)
        {
            if (CurrentSettingIndex >= 0 && CurrentSettingIndex < Settings.Count)
            {
                setting = Settings[CurrentSettingIndex];
                return true;
            }

            OnError?.Invoke("未选择有效的应用。");
            setting = null!;
            return false;
        }

        public void SelectSetting(string projectId)
        {
            int index = Settings.ToList().FindIndex(x => x.ProjectId == projectId);
            if (index >= 0) CurrentSettingIndex = index;
        }

        public void DeleteSetting(string projectId)
        {
            if (Downloading) return;
            var item = Settings.FirstOrDefault(x => x.ProjectId == projectId);
            if (item == null) return;
            var selected = Settings.ElementAtOrDefault(CurrentSettingIndex);
            try
            {
                SettingHelper.SaveSetting(Settings.Where(entry => entry != item).ToList());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                OnError?.Invoke($"无法保存应用列表，已保留原来的快捷方式。{ex.Message}");
                return;
            }
            Settings.Remove(item);
            var index = selected != null && selected != item ? Settings.IndexOf(selected) : Settings.Count > 0 ? 0 : -1;
            if (CurrentSettingIndex == index) RefreshSelectedProject();
            else CurrentSettingIndex = index;
            LogMessages.Add($"已移除 {projectId} 的快捷方式，安装文件和存档已保留。");
        }

        public void RequestUninstall(string projectId)
        {
            if (Downloading || Redeeming || UninstallPromptVisible) return;
            var item = Settings.FirstOrDefault(x => x.ProjectId == projectId);
            if (item == null) return;
            if (!item.Setting.TryGetLocalPath(out _) || !File.Exists(item.Setting.ManifestFile))
            {
                OnError?.Invoke("未找到安装清单，无法确认哪些文件属于此应用。已保留全部文件。");
                return;
            }
            PendingUninstall = item;
        }

        public void CancelUninstall()
        {
            if (!Uninstalling) PendingUninstall = null;
        }

        public async Task ConfirmUninstall()
        {
            var item = PendingUninstall;
            if (item == null || Uninstalling) return;
            try
            {
                if (!Settings.Contains(item) || Downloading || Redeeming)
                {
                    OnError?.Invoke("应用状态已更改，请重新确认卸载。");
                    return;
                }
                if (Settings.Any(x => x != item && item.Setting.SharesInstallationFolderWith(x.Setting)))
                {
                    OnError?.Invoke("安装目录与其他应用重叠，已取消卸载。");
                    return;
                }

                Uninstalling = true;
                if (IsSelected(item)) ++_checkVersion;
                using var updater = new LauncherUpdater(item.Setting, manager);
                var removed = await Task.Run(updater.Uninstall);
                LogMessages.Add($"已卸载 {item.ProjectId}，移除 {removed} 个原始文件。新增和修改过的文件已保留。");
            }
            catch (Exception ex)
            {
                OnError?.Invoke($"卸载未完成。{ex.Message}");
            }
            finally
            {
                if (Uninstalling && Settings.Contains(item))
                {
                    item.RefreshIcon(force: true);
                    if (IsSelected(item)) RefreshSelectedProject();
                }
                Uninstalling = false;
                PendingUninstall = null;
            }
        }

        public void ModifySetting(string projectId)
        {
            if (Downloading) return;
            var setting = Settings.FirstOrDefault(x => x.ProjectId == projectId);
            if (setting != null)
                new CreateNewProfileWindow(Settings, setting, this).Show();
        }

        public void OpenFolder(string projectId)
        {
            var setting = Settings.FirstOrDefault(x => x.ProjectId == projectId);
            if (setting != null)
            {
                if (setting.Setting.TryGetLocalPath(out var localPath) && Directory.Exists(localPath))
                    Process.Start("explorer.exe", localPath);
                else
                    OnError?.Invoke("应用目录不存在。");
            }
        }

        private async Task InitLogin()
        {
            LoadLocalSettings();
            var version = _sessionVersion;
            var (state, account) = await manager.GetSessionAsync();
            if (version != _sessionVersion || state == LauncherUpdateManager.SessionState.Invalid) return;
            if (state == LauncherUpdateManager.SessionState.Unreachable)
            {
                var offline = SettingHelper.LoadOrCreateSetting().FindAll(item => manager.OfflineExpiry(item).HasValue);
                if (offline.Count == 0) return;
                UserName = account;
                IsLoggedIn = true;
                ReplaceCatalog(offline);
                LogMessages.Add("暂时无法联网，仅恢复已安装且离线授权有效的云端应用。");
                return;
            }
            await LoadAccountAsync(account ?? "");
        }

        private async Task LoadAccountAsync(string account)
        {
            var version = ++_sessionVersion;
            UserName = account;
            IsLoggedIn = true;
            try
            {
                var (error, projects) = await manager.GetProjectsAsync();
                if (version != _sessionVersion) return;
                if (error != null || projects == null)
                {
                    LogMessages.Add($"获取项目列表失败：{error}");
                    return;
                }
                if (!Downloading && !Uninstalling) MergeProjects(projects, account);
            }
            catch (Exception ex)
            {
                if (version == _sessionVersion) OnError?.Invoke($"加载项目时出错：{ex.Message}");
            }
        }

        private void LoadLocalSettings()
        {
            var localSettings = SettingHelper.LoadOrCreateSetting();
            foreach (var item in ConvertSetting(localSettings.FindAll(x => x.CatalogId == null)))
            {
                Settings.Add(item);
            }
            InitCurrentSetting();
        }
        public Task RepairSetting(string projectId)
        {
            var setting = Settings.FirstOrDefault(x => x.ProjectId == projectId);
            return setting == null ? Task.CompletedTask : DownloadAsync(setting, repair: true);
        }

        partial void OnCurrentSettingIndexChanged(int oldValue, int newValue)
            => RefreshSelectedProject();

        internal void RefreshSelectedProject()
        {
            var newValue = CurrentSettingIndex;
            if (Settings.Count > 0 && newValue >= 0 && newValue < Settings.Count)
            {
                var current = Settings[newValue];
                var info = current.Setting.Listing;
                Title = string.IsNullOrWhiteSpace(info?.DisplayName) ? current.ProjectId : info.DisplayName;
                var channel = string.Join(" · ", new[] { info?.Platform, info?.Channel }.Where(s => !string.IsNullOrWhiteSpace(s)));
                ListingHeadline = !string.IsNullOrWhiteSpace(info?.Notice) ? "公告  " + info.Notice
                    : string.IsNullOrEmpty(channel) ? "查看应用详情" : channel;
                ListingText = string.Join(Environment.NewLine + Environment.NewLine, new[] {
                    Title, channel, info?.Summary, string.IsNullOrWhiteSpace(info?.Notice) ? null : "公告  " + info.Notice
                }.Where(s => !string.IsNullOrWhiteSpace(s)));
                HasListing = info != null && !string.IsNullOrWhiteSpace(channel + info.Summary + info.Notice);
                current.RefreshIcon();
                ImgAvatar = current.AppIcon;
                if (Downloading) CurrentButtonState = LauncherButtonState.Checking;
                else _ = UpdateButtonState(current);
                LauncherButtonEnabled = true;
            }
            else
            {
                ImgAvatar = null;
                HasListing = false;
                ListingHeadline = ListingText = "";
                Title = "NHLauncher";
                LauncherButtonEnabled = false;
            }
        }
        public Task CheckUpdate()
        {
            if (Downloading || CurrentButtonState == LauncherButtonState.Checking || !TryGetCurrentSetting(out var current)) return Task.CompletedTask;
            return UpdateButtonState(current, manual: true);
        }

        public async Task LauncherButtonCommand()
        {
            if (Downloading || UninstallPromptVisible || !TryGetCurrentSetting(out var current)) return;
            if (CurrentButtonState == LauncherButtonState.Checking) return;
            if (CurrentButtonState == LauncherButtonState.Retry)
            {
                await CheckUpdate();
                return;
            }
            if (current.Setting.InstallationPending || (CurrentButtonState != LauncherButtonState.Launch &&
                CurrentButtonState != LauncherButtonState.OfflineLaunch))
            {
                await DownloadAsync(current);
                return;
            }

            await LaunchInstalledAsync(current, allowOptional: false);
        }

        public Task LaunchPrevious() => CanLaunchPrevious && TryGetCurrentSetting(out var item)
            ? LaunchInstalledAsync(item, allowOptional: true) : Task.CompletedTask;

        private async Task LaunchInstalledAsync(LauncherSettingWrapper current, bool allowOptional)
        {
            if (Downloading || UninstallPromptVisible || current.Setting.InstallationPending) return;
            // 点击启动时重查，避免停留在旧页面期间版本策略已经改变。
            if (current.Setting.CatalogId.HasValue || IsLoggedIn)
            {
                var version = _checkVersion + 1;
                await UpdateButtonState(current);
                if (version != _checkVersion || !IsSelected(current) || Downloading || UninstallPromptVisible ||
                    current.Setting.InstallationPending) return;
            }
            if (CurrentButtonState == LauncherButtonState.OfflineLaunch)
            {
                if (!manager.OfflineExpiry(current.Setting).HasValue)
                {
                    CurrentButtonState = LauncherButtonState.Retry;
                    return;
                }
            }
            else if (CurrentButtonState != LauncherButtonState.Launch && !(allowOptional && CanLaunchPrevious)) return;
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = ExecutablePath(current),
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true
                });
                if (process != null && CurrentButtonState != LauncherButtonState.OfflineLaunch)
                    _ = manager.ReportLaunchAsync(current.Setting);
                OnStart?.Invoke();
            }
            catch (Exception ex)
            {
                OnError?.Invoke(ex.Message);
            }
        }

        public void CancelDownload()
        {
            if (_downloadCancellation == null || CancelPending) return;
            CancelPending = true;
            DownloadText = "正在取消...";
            _downloadCancellation.Cancel();
        }

        private async Task RunDownloadAsync(LauncherSettingWrapper setting, bool repair)
        {
            using var cancellation = _downloadCancellation = new CancellationTokenSource();
            DownloadProgress = 0;
            DownloadText = "正在获取清单...";
            var report = _activeProgress = new ProgressReport(this);
            try
            {
                using var updater = new LauncherUpdater(setting.Setting, manager);
                if (repair || !File.Exists(ExecutablePath(setting)))
                    await updater.UpdateAllAsync(report, report.ReportFile, cancellation.Token);
                else
                    await updater.UpdateAsync(report, report.ReportFile, cancellation.Token);

                DownloadProgress = 100;
                DownloadText = "下载完成！";
                LogMessages.Add($"{setting.ProjectId} {(repair ? "修复" : "下载")}完成。");
                setting.RefreshIcon(force: true);
                if (IsSelected(setting))
                {
                    ImgAvatar = setting.AppIcon;
                    CurrentButtonState = File.Exists(ExecutablePath(setting)) ? LauncherButtonState.Launch : LauncherButtonState.Download;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                DownloadProgress = 0;
                DownloadText = repair ? "修复已取消。" : "下载已取消。";
                LogMessages.Add($"{setting.ProjectId} {DownloadText}重试时将复用已下载的内容。");
            }
            catch (Exception ex)
            {
                DownloadText = repair ? "修复失败。" : "下载失败。";
                OnError?.Invoke($"{setting.ProjectId} {DownloadText}{ex.Message}");
            }
            finally
            {
                if (IsSelected(setting) && setting.Setting.InstallationPending)
                    CurrentButtonState = LauncherButtonState.Resume;
                else if (IsSelected(setting) && CurrentButtonState == LauncherButtonState.Checking)
                    CurrentButtonState = LauncherButtonState.Retry;
                _activeProgress = null;
                _downloadCancellation = null;
                CancelPending = false;
            }
        }

        private bool IsSelected(LauncherSettingWrapper setting)
            => CurrentSettingIndex >= 0 && CurrentSettingIndex < Settings.Count && Settings[CurrentSettingIndex] == setting;

        private static string ExecutablePath(LauncherSettingWrapper setting)
            => setting.Setting.TryGetLocalPath(out var path) ? Combine(path, setting.Setting.AppName) : string.Empty;

        private async Task UpdateButtonState(LauncherSettingWrapper setting, bool manual = false)
        {
            var version = ++_checkVersion;
            if (setting.Setting.InstallationPending)
            {
                CurrentButtonState = LauncherButtonState.Resume;
                if (manual) LogMessages.Add("上次安装未完成，请继续安装。");
                return;
            }
            if (!File.Exists(ExecutablePath(setting)))
            {
                CurrentButtonState = LauncherButtonState.Download;
                return;
            }

            if (Downloading) return;
            if (!manual && !IsLoggedIn)
            {
                CurrentButtonState = setting.Setting.CatalogId.HasValue ? LauncherButtonState.Retry : LauncherButtonState.Launch;
                return;
            }
            CurrentButtonState = LauncherButtonState.Checking;
            try
            {
                using var updater = new LauncherUpdater(setting.Setting, manager);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var result = await updater.CheckUpdateAsync(timeout.Token);
                // 旧请求返回时，用户可能已经切换了应用或开始了下载。
                if (version != _checkVersion || !IsSelected(setting)) return;
                CurrentButtonState = result switch
                {
                    LauncherUpdater.UpdateRequirement.Required => LauncherButtonState.RequiredUpdate,
                    LauncherUpdater.UpdateRequirement.RestoreStable => LauncherButtonState.RestoreStable,
                    LauncherUpdater.UpdateRequirement.Optional => LauncherButtonState.Update,
                    _ => LauncherButtonState.Launch
                };
                if (result == LauncherUpdater.UpdateRequirement.RestoreStable)
                    LogMessages.Add("此账号使用稳定版，请先切换到对应版本。");
                else if (result == LauncherUpdater.UpdateRequirement.Required)
                    LogMessages.Add("当前版本低于最低启动要求，更新完成后可启动。");
                else if (manual)
                    LogMessages.Add(CanLaunchPrevious ? "有可选更新，也可以启动旧版。" : "当前已是最新版本。");
            }
            catch (Exception ex)
            {
                if (version != _checkVersion || !IsSelected(setting)) return;
                if ((ex is System.Net.Http.HttpRequestException || ex is OperationCanceledException) &&
                    manager.OfflineExpiry(setting.Setting) is DateTime end)
                {
                    CurrentButtonState = LauncherButtonState.OfflineLaunch;
                    LogMessages.Add($"离线启动许可有效至 {end.ToLocalTime():yyyy-MM-dd HH:mm}。");
                    return;
                }
                CurrentButtonState = setting.Setting.CatalogId.HasValue ? LauncherButtonState.Retry : LauncherButtonState.Launch;
                if (manual || setting.Setting.CatalogId.HasValue)
                    LogMessages.Add("无法检查更新，请刷新应用或重试。" + ex.Message);
            }
        }

        public void AddAppCommand()
        {
            if (Downloading) return;
            try
            {
                new CreateNewProfileWindow(Settings, this).Show();
            }
            catch (Exception ex)
            {
                OnError?.Invoke(ex.Message);
            }
        }

        public void MinimalCommand()
        {
            owner?.GetWindow()?.Hide();
        }

        public void LoginCommand()
        {
            if (_loginWindow is { IsVisible: true })
            {
                _loginWindow.Activate();
                return;
            }

            _loginWindow = new LoginWindow(new LoginViewModel
            {
                manager = manager,
                OnLoginSuccess = async account =>
                {
                    LogMessages.Add($"欢迎回来，{account}！");
                    await LoadAccountAsync(account);
                }
            });
            _loginWindow.Closed += (_, _) => _loginWindow = null;
            _loginWindow.Show();
        }

        public Task RefreshProjects()
            => IsLoggedIn && !Downloading ? LoadAccountAsync(UserName ?? "") : Task.CompletedTask;

        private void MergeProjects(List<Project> projects, string account)
        {
            var saved = Settings.Where(x => !x.Setting.CatalogId.HasValue).Select(x => x.Setting)
                .Concat(SettingHelper.LoadOrCreateSetting().Where(x => x.CatalogId.HasValue));
            var merged = ProjectCatalog.Merge(saved, projects, account, manager.Endpoint);
            SettingHelper.SaveSetting(merged);
            ReplaceCatalog(merged.FindAll(x => x.CatalogId.HasValue));
            LogMessages.Add($"已同步 {projects.Count} 个可用项目。");
        }

        private void ReplaceCatalog(List<LauncherSetting> catalog)
        {
            var selected = Settings.ElementAtOrDefault(CurrentSettingIndex)?.ProjectId;
            ++_checkVersion;
            CurrentSettingIndex = -1;
            for (int i = Settings.Count - 1; i >= 0; i--)
                if (Settings[i].Setting.CatalogId.HasValue) Settings.RemoveAt(i);
            foreach (var item in ConvertSetting(catalog)) Settings.Add(item);
            var index = Settings.ToList().FindIndex(x => x.ProjectId == selected);
            if (index >= 0) CurrentSettingIndex = index;
            else InitCurrentSetting();
        }

        private void InitCurrentSetting()
        {
            CurrentSettingIndex = Settings?.Count > 0 ? 0 : -1;
        }

        public async Task RedeemCode()
        {
            if (Redeeming || !IsLoggedIn || Downloading) return;
            if (string.IsNullOrWhiteSpace(ActivationCode))
            {
                RedemptionStatus = "请输入兑换码。";
                return;
            }
            Redeeming = true;
            RedemptionStatus = "正在兑换…";
            try
            {
                var error = await manager.RedeemAsync(ActivationCode);
                if (error != null)
                {
                    RedemptionStatus = error;
                    return;
                }
                ActivationCode = "";
                RedemptionStatus = "兑换成功。";
                await RefreshProjects();
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
            {
                RedemptionStatus = "未能确认兑换结果，请刷新应用列表。";
            }
            finally { Redeeming = false; }
        }

        public async Task LogoutCommand()
        {
            if (Downloading || Redeeming || _loggingOut || !IsLoggedIn) return;
            _loggingOut = true;
            try
            {
                ActivationCode = RedemptionStatus = "";
                ++_sessionVersion;
                ++_checkVersion;
                var result = await manager.LogoutAsync();
                UserName = "";
                IsLoggedIn = false;
                ReplaceCatalog(new List<LauncherSetting>());
                if (result != "成功") OnError?.Invoke(result);
            }
            finally { _loggingOut = false; }
        }

        public void SetCommand()
        {
            if (currrentSettingWindow != null && currrentSettingWindow.IsVisible)
            {
                currrentSettingWindow.Activate();
                return;
            }
            else
            {
                currrentSettingWindow = new SettingWindow();
                currrentSettingWindow.Closed += (s, e) => currrentSettingWindow = null;
                currrentSettingWindow.Show();
            }
        }

        public void CloseCommand()
        {
            Environment.Exit(10010);
        }

        private sealed class ProgressReport(MainViewModel owner) : IProgress<double>
        {
            private volatile int _value;
            private volatile string? _message;
            private int _queued;

            public void Report(double value)
            {
                _value = (int)value;
                QueueRefresh();
            }

            public void ReportFile(string message)
            {
                if (message == "c") return;
                _message = message;
                QueueRefresh();
            }

            private void QueueRefresh()
            {
                if (System.Threading.Interlocked.Exchange(ref _queued, 1) != 0) return;
                Dispatcher.UIThread.Post(() =>
                {
                    System.Threading.Interlocked.Exchange(ref _queued, 0);
                    if (owner._activeProgress != this || owner.CancelPending) return;
                    owner.DownloadProgress = _value;
                    var message = _message;
                    if (string.IsNullOrEmpty(message)) return;
                    owner.DownloadText = message[0] == 's'
                        ? $"已存在 {message[1..]}，跳过下载。"
                        : $"正在下载 {message[1..]}...";
                });
            }
        }
    }

    public class LauncherSettingWrapper : ObservableObject
    {
        public LauncherSetting Setting { get; }

        public string ProjectId => Setting.ProjectId;

        private Bitmap? _fileIcon;
        private (DateTime Modified, long Size)? _iconVersion;
        private bool _iconLoaded;

        public Bitmap AppIcon
        {
            get
            {
                if (!_iconLoaded) RefreshIcon();
                return _fileIcon ?? ImageHelper.DefaultMap;
            }
        }

        internal void RefreshIcon(bool force = false)
        {
            var old = _fileIcon;
            var notify = _iconLoaded;
            Bitmap? next = null;
            (DateTime Modified, long Size)? version = null;
            try
            {
                if (Setting.TryGetLocalPath(out var directory))
                {
                    var file = new FileInfo(Combine(directory, Setting.AppIcon));
                    if (file.Exists)
                    {
                        version = (file.LastWriteTimeUtc, file.Length);
                        if (!force && _iconLoaded && _iconVersion == version) return;
                        next = ImageHelper.LoadFromFile(file.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or NotSupportedException)
            {
                Debug.WriteLine($"项目图标无法解码：{ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时锁定时，下次选中项目再重试。
                version = null;
            }

            _iconLoaded = true;
            _iconVersion = version;
            _fileIcon = next;
            if (notify && old != next) OnPropertyChanged(nameof(AppIcon));
            if (old != null) Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background);
        }

        internal void ReleaseIcon()
        {
            if (_fileIcon != null) Dispatcher.UIThread.Post(_fileIcon.Dispose, DispatcherPriority.Background);
            _fileIcon = null;
            _iconLoaded = false;
        }

        public ICommand SelectCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand ModifyCommand { get; }
        public ICommand RepairCommand { get; }
        public ICommand OpenFolderCommand { get; }
        public ICommand UninstallCommand { get; }

        public LauncherSettingWrapper(Action<string> select, Action<string> delete, Action<string> modify, Func<string, Task> repair,
            Action<string> openFolder, Action<string> uninstall, LauncherSetting setting)
        {
            Setting = setting;
            SelectCommand = new RelayCommand(() => select?.Invoke(setting.ProjectId));
            DeleteCommand = new RelayCommand(() => delete?.Invoke(setting.ProjectId));
            ModifyCommand = new RelayCommand(() => modify?.Invoke(setting.ProjectId));
            RepairCommand = new AsyncRelayCommand(() => repair(setting.ProjectId));
            OpenFolderCommand = new RelayCommand(() => openFolder?.Invoke(setting.ProjectId));
            UninstallCommand = new RelayCommand(() => uninstall(setting.ProjectId));
        }
    }
}
