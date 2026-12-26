using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using LauncherHotupdate.Core;
using MsBox.Avalonia;
using MsBox.Avalonia.Enums;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace NHLauncher.ViewModels
{
    internal partial class SettingViewModel : ViewModelBase
    {
        private readonly Window owner;
        private static readonly string SettingFile = Path.Combine(AppContext.BaseDirectory, "updater.json");

        [ObservableProperty]
        private bool updating;

        [ObservableProperty]
        private int downloadProgress;

        public SettingViewModel(Window owner)
        {
            this.owner = owner;
        }
        public async Task CheckUpdateCommand()
        {
            if (Updating) return;
            Updating = true;
            DownloadProgress = 0;
            try
            {
                if (!File.Exists(SettingFile))
                {
                    var msgBox = MessageBoxManager.GetMessageBoxStandard("错误", "未找到 updater.json 文件", ButtonEnum.Ok, Icon.Error);
                    await msgBox.ShowAsPopupAsync(owner);
                    return;
                }

                var json = File.ReadAllText(SettingFile);
                var setting = JsonConvert.DeserializeObject<LauncherSetting>(json)
                    ?? throw new InvalidDataException("updater.json 缺少更新配置。");

                using var manager = new LauncherUpdateManager();
                using var updater = new LauncherUpdater(setting, manager);
                var localManifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.json");
                var local = updater.LoadInstalledManifest(localManifestPath);
                var remote = await updater.GetRemoteManifestAsync();
                var canUpdate = updater.HasUpdate(local, remote);

                if (!canUpdate)
                {
                    var noUpdateBox = MessageBoxManager.GetMessageBoxStandard("提示", "当前已是最新版本。", ButtonEnum.Ok, Icon.Info);
                    await noUpdateBox.ShowAsPopupAsync(owner);
                    return;
                }

                var resultBox = MessageBoxManager.GetMessageBoxStandard(
                    "发现更新",
                    "检测到有新版本，是否下载？",
                    ButtonEnum.YesNo,
                    Icon.Question);

                var res = await resultBox.ShowAsPopupAsync(owner);
                if (res != ButtonResult.Yes) return;

                // 暂存目录可能来自上次推迟的更新。逐个复核文件，安装清单由独立更新程序复制。
                await updater.UpdateAllAsync(new Progress<double>(value => DownloadProgress = (int)value));

                var restartBox = MessageBoxManager.GetMessageBoxStandard(
                    "下载完成",
                    "更新文件已准备好，是否立即重启并安装？",
                    ButtonEnum.YesNo,
                    Icon.Info);

                var restartRes = await restartBox.ShowAsPopupAsync(owner);

                if (restartRes == ButtonResult.Yes)
                {
                    string updaterExe = Path.Combine(AppContext.BaseDirectory, "NHLauncher.Updater.exe");
                    if (File.Exists(updaterExe))
                    {
                        await Task.Run(() => updater.StartLauncherInstall(package =>
                        {
                            using var process = Process.Start(new ProcessStartInfo
                            {
                                FileName = updaterExe,
                                ArgumentList = { AppContext.BaseDirectory, package, "NHLauncher.Desktop.exe" },
                                WorkingDirectory = AppContext.BaseDirectory,
                                UseShellExecute = true
                            }) ?? throw new InvalidOperationException("未能启动更新程序。");
                        }));
                        owner.Close();
                        Environment.Exit(10086);
                    }
                    else
                    {
                        var missingBox = MessageBoxManager.GetMessageBoxStandard("错误", "找不到 NHLauncher.Updater.exe", ButtonEnum.Ok, Icon.Error);
                        await missingBox.ShowAsPopupAsync(owner);
                    }
                }

            }
            catch (Exception ex)
            {
                var failBox = MessageBoxManager.GetMessageBoxStandard(
                    "更新失败",
                    $"更新过程中出现错误:\n{ex.Message}\n请稍后重试。",
                    ButtonEnum.Ok,
                    Icon.Error);

                await failBox.ShowAsPopupAsync(owner);
            }
            finally
            {
                Updating = false;
            }
        }

        public void CancelCommand()
        {
            if (Updating) return;
            owner.Close();
        }

    }
}
