using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace NHLauncher.ViewModels
{
    public sealed class DownloadJob
    {
        internal LauncherSettingWrapper Item { get; }
        internal bool Repair { get; }
        public string Label => (Repair ? "修复  " : "下载  ") + Item.ProjectId;
        public ICommand RemoveCommand { get; }
        public ICommand MoveFirstCommand { get; }

        internal DownloadJob(LauncherSettingWrapper item, bool repair, ObservableCollection<DownloadJob> queue)
        {
            Item = item;
            Repair = repair;
            RemoveCommand = new RelayCommand(() => queue.Remove(this));
            MoveFirstCommand = new RelayCommand(() =>
            {
                int index = queue.IndexOf(this);
                if (index > 0) queue.Move(index, 0);
            });
        }
    }

    public partial class MainViewModel
    {
        private readonly ObservableCollection<DownloadJob> _waiting = new();
        public ReadOnlyObservableCollection<DownloadJob> DownloadQueue { get; }
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CanQueueSelected), nameof(ActiveDownloadText))]
        private DownloadJob? activeDownload;

        public string ActiveDownloadText => ActiveDownload?.Label ?? string.Empty;
        public bool CanQueueSelected => Downloading && Settings.ElementAtOrDefault(CurrentSettingIndex) is { } item &&
            item.Setting.TryGetLocalPath(out _) && !HasTaskFor(item);

        private bool HasTaskFor(LauncherSettingWrapper item)
            => (ActiveDownload is { } active && item.Setting.SharesInstallationFolderWith(active.Item.Setting)) ||
               _waiting.Any(job => item.Setting.SharesInstallationFolderWith(job.Item.Setting));

        public void ClearWaiting() => _waiting.Clear();

        public Task QueueSelected()
            => CanQueueSelected ? DownloadAsync(Settings[CurrentSettingIndex]) : Task.CompletedTask;

        private async Task DownloadAsync(LauncherSettingWrapper item, bool repair = false)
        {
            if (UninstallPromptVisible || Redeeming || _loggingOut) return;
            if (!item.Setting.TryGetLocalPath(out _))
            {
                OnError?.Invoke($"{item.ProjectId} 的安装目录无效。");
                return;
            }
            if (HasTaskFor(item))
            {
                LogMessages.Add($"{item.ProjectId} 的安装目录与已有任务重叠。");
                return;
            }

            var job = new DownloadJob(item, repair, _waiting);
            if (Downloading)
            {
                _waiting.Add(job);
                LogMessages.Add($"已排队  {job.Label}");
                return;
            }

            ++_checkVersion;
            Downloading = true;
            try
            {
                while (true)
                {
                    ActiveDownload = job;
                    // 到达队首才检查会话、清单和安装状态，避免复用排队前的授权或版本。
                    if (Settings.Contains(job.Item))
                        await RunDownloadAsync(job.Item, job.Repair);
                    if (_waiting.Count == 0) break;
                    job = _waiting[0];
                    _waiting.RemoveAt(0);
                }
            }
            finally
            {
                ActiveDownload = null;
                Downloading = false;
            }

            // 用户可能切换到了未参与本轮下载的应用。
            if (CurrentButtonState == LauncherButtonState.Checking && TryGetCurrentSetting(out var selected))
                await UpdateButtonState(selected);
        }
    }
}
