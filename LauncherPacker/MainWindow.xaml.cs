using Launcher.Shared;
using LauncherHotupdate.Core;
using Microsoft.Win32;
using Newtonsoft.Json;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Collections.Generic;

namespace LauncherPacker
{
    public partial class MainWindow : Window
    {
        public static readonly RoutedCommand SaveCommand = new RoutedCommand();
        public PackerProject CurrentProject;
        private PackerProject? LoadedProject { get; set; }

        private static readonly HttpClient httpClient = new HttpClient()
        {
            MaxResponseContentBufferSize = 1024L * 1024L * 1024L,
            Timeout = TimeSpan.FromMinutes(10)
        };

        private const int batchSize = 1;
        private int _uploadGeneration;

        public MainWindow()
        {
            InitializeComponent();
            CurrentProject = new PackerProject();
            LauncherPackerSetting.GetPackerSetting();

            // 快捷键绑定
            InputBindings.Add(new KeyBinding(SaveCommand, new KeyGesture(Key.S, ModifierKeys.Control)));
            CommandBindings.Add(new CommandBinding(SaveCommand, SaveProject));

            Change2Upload(null, null);

        }

        #region 文件夹与项目操作

        private void SelectFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new OpenFolderDialog
                {
                    Title = "请选择文件夹",
                    Multiselect = false
                };

                if (dialog.ShowDialog() == true)
                {
                    FolderPathTextBox.Text = dialog.FolderName;
                }
            }
            catch (Exception ex)
            {
                ShowError("选择文件夹时出错", ex);
            }
        }

        private void CreateProject(object? sender, RoutedEventArgs? e)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(FolderPathTextBox.Text))
                {
                    MessageBox.Show("请先选择项目文件夹。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var dialog = new SaveFileDialog
                {
                    Title = "保存Packer项目文件",
                    Filter = "Packer Project Files (*.packerproj)|*.packerproj",
                    FileName = "NewProject.packerproj"
                };

                if (dialog.ShowDialog() == true)
                {
                    SaveProjectFile(dialog.FileName);
                    MessageBox.Show("项目已成功创建并保存。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ShowError("创建项目时出错", ex);
            }
        }

        private bool CheckUnsavedChanges() => LoadedProject != null && LoadedProject != CurrentProject;

        private bool ConfirmDiscardChanges() => !CheckUnsavedChanges() ||
            MessageBox.Show("当前项目有未保存的更改，确定放弃这些更改吗？", "确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!e.Cancel && !ConfirmDiscardChanges()) e.Cancel = true;
        }

        private void SaveProjectFile(string fileName)
        {
            var path = Path.GetFullPath(fileName);
            var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            var snapshot = CurrentProject with { PackerProjectFilePath = path };
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(snapshot));
                File.Move(temp, path, overwrite: true);
                CurrentProject.PackerProjectFilePath = path;
                LoadedProject = snapshot;
            }
            finally
            {
                File.Delete(temp);
            }
        }

        private void LoadProject(PackerProject project)
        {
            CurrentProject = project;
            RequireUpdate.IsChecked = false;
            RolloutText.Text = "100";
            IsFreeCheckBox.IsChecked = project.IsFree;
            FolderPathTextBox.Text = project.ProjectPath;
            RemoteURLText.Text = project.ProjectRemoteUrl;
            LoadedProject = CurrentProject with { };
        }

        private void OpenProject(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = "请选择Packer项目文件",
                    Multiselect = false,
                    Filter = "Packer Project Files (*.packerproj)|*.packerproj"
                };

                if (dialog.ShowDialog() == true)
                {
                    string filePath = dialog.FileName;
                    var project = JsonConvert.DeserializeObject<PackerProject>(File.ReadAllText(filePath))
                                  ?? throw new Exception("反序列化错误");
                    project.PackerProjectFilePath = filePath;
                    if (!ConfirmDiscardChanges()) return;
                    LoadProject(project);
                    MessageBox.Show("项目已成功打开。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ShowError("打开项目文件时出错", ex);
            }
        }

        private void SaveProject(object? sender, RoutedEventArgs? e)
        {
            try
            {
                if (string.IsNullOrEmpty(FolderPathTextBox.Text))
                {
                    MessageBox.Show("请先选择项目文件夹。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (LoadedProject == null)
                {
                    CreateProject(null, null);
                }
                else
                {
                    SaveProjectFile(LoadedProject.PackerProjectFilePath!);
                    MessageBox.Show("项目已成功保存。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                ShowError("保存项目时出错", ex);
            }
        }

        #endregion

        #region 界面切换

        private void HideAll()
        {
            Power.Visibility = Visibility.Hidden;
            Register.Visibility = Visibility.Hidden;
            Uploader.Visibility = Visibility.Hidden;
        }

        private void Change2Upload(object? sender, RoutedEventArgs? e)
        {
            HideAll();
            Uploader.Visibility = Visibility.Visible;
            FuncNameText.Text = "上传";
        }

        private void Change2Power(object? sender, RoutedEventArgs? e)
        {
            HideAll();
            Power.Visibility = Visibility.Visible;
            FuncNameText.Text = "赋权";
        }

        private void Change2Register(object? sender, RoutedEventArgs? e)
        {
            HideAll();
            Register.Visibility = Visibility.Visible;
            FuncNameText.Text = "注册";
        }

        #endregion

        #region 用户操作 (注册/授权)

        private async void GivePower(object sender, RoutedEventArgs e)
            => await ChangeAccessAsync(true);

        private async void RevokePower(object sender, RoutedEventArgs e)
            => await ChangeAccessAsync(false);

        private async Task ChangeAccessAsync(bool grant)
        {
            string hotUpdateApi, apiKey;
            GetConfig(out hotUpdateApi, out apiKey);

            var projectNames = ProjectNameText.Text?.Trim();
            var userName = UserNameText.Text?.Trim();

            if (string.IsNullOrWhiteSpace(projectNames) || string.IsNullOrWhiteSpace(userName))
            {
                MessageBox.Show("用户名或项目名不能为空！");
                return;
            }

            var days = GrantDays.Text.Trim();
            if (grant && days.Length > 0 && (!int.TryParse(days, out var n) || n is < 1 or > 3650))
            {
                MessageBox.Show("请输入 1 至 3650 的授权天数，留空表示永久。");
                return;
            }
            if (!grant && MessageBox.Show($"确认撤销 {userName} 对 {projectNames} 的授权？免费项目仍可访问。",
                "撤销授权", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

            using var form = new MultipartFormDataContent
            {
                { new StringContent(grant ? "givepower" : "revokepower"), "cmd" },
                { new StringContent(userName), "userName" },
                { new StringContent(projectNames), "projectNames" },
                { new StringContent(apiKey), "apiKey" }
            };

            if (grant && days.Length > 0) form.Add(new StringContent(days), "days");
            await SendPostRequest(hotUpdateApi, form, grant
                ? $"已授权 {userName} 访问 {projectNames}" : $"已撤销 {userName} 对 {projectNames} 的授权");
        }

        private async void RegisterCommand(object sender, RoutedEventArgs e)
        {
            string hotUpdateApi, apiKey;
            GetConfig(out hotUpdateApi, out apiKey);

            var userName = UserNameRegisterText.Text?.Trim();
            var password = PasswordText?.Text?.Trim();

            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
            {
                MessageBox.Show("用户名或密码不能为空！");
                return;
            }

            var clientHash = PasswordHelper.HashPasswordClient(password);

            var form = new MultipartFormDataContent
            {
                { new StringContent("register"), "cmd" },
                { new StringContent(userName), "userName" },
                { new StringContent(clientHash), "password" },
                { new StringContent(apiKey), "apiKey" }
            };

            await SendPostRequest(hotUpdateApi, form, $"注册成功！用户名：{userName}");
        }

        private async Task SendPostRequest(string url, MultipartFormDataContent form, string successMessage)
        {
            try
            {
                var response = await httpClient.PostAsync(url, form);
                var content = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    MessageBox.Show(successMessage);
                }
                else
                {
                    MessageBox.Show($"操作失败：{content}");
                }
            }
            catch (Exception ex)
            {
                ShowError("请求异常", ex);
            }
        }

        #endregion

        #region Manifest & Upload

        private sealed record ReleaseHistory(string CurrentVersion, string[] Versions);
        private int _historyRequest;

        private async void LoadVersions(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource != VersionMenu) return;
            var request = ++_historyRequest;
            void Status(string label)
            {
                VersionMenu.Items.Clear();
                VersionMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = label, IsEnabled = false });
            }
            var path = CurrentProject.ProjectRemoteUrl;
            if (string.IsNullOrWhiteSpace(path)) { Status("请先选择项目并填写远程路径"); return; }
            Status("正在读取版本…");
            try
            {
                GetConfig(out var api, out var key);
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["cmd"] = "releases", ["apiKey"] = key, ["targetPath"] = path
                });
                using var response = await httpClient.PostAsync(api, form);
                var json = await response.Content.ReadAsStringAsync();
                if (request != _historyRequest) return;
                if (!response.IsSuccessStatusCode) { Status("未能获取版本列表，请检查项目和服务端版本"); return; }
                var history = JsonConvert.DeserializeObject<ReleaseHistory>(json);
                if (history?.Versions == null) { Status("版本记录无效"); return; }
                Status($"当前版本  {history.CurrentVersion}");
                foreach (var version in history.Versions)
                {
                    var item = new System.Windows.Controls.MenuItem { Header = $"恢复到  {version}" };
                    item.Click += async (_, _) => await RollbackAsync(api, key, path, history.CurrentVersion, version);
                    VersionMenu.Items.Add(item);
                }
            }
            catch (Exception) { if (request == _historyRequest) Status("读取版本失败，请重新打开菜单"); }
        }

        private async Task RollbackAsync(string api, string key, string path, string current, string version)
        {
            if (!UploadButton.IsEnabled || CurrentProject.ProjectRemoteUrl != path) return;
            if (MessageBox.Show($"将 {path} 从 {current} 恢复到 {version} 的内容？客户端下次检查时将收到新版本。",
                "恢复历史版本", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            UploadButton.IsEnabled = GenerateManifest.IsEnabled = VersionMenu.IsEnabled = false;
            try
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["cmd"] = "rollback", ["apiKey"] = key, ["targetPath"] = path,
                    ["version"] = version, ["currentVersion"] = current
                });
                using var result = await httpClient.PostAsync(api, form);
                var reply = await result.Content.ReadAsStringAsync();
                if (!result.IsSuccessStatusCode) { MessageBox.Show($"恢复失败，{reply}"); return; }
                var published = JsonConvert.DeserializeObject<ReleaseHistory>(reply);
                MessageBox.Show($"已恢复 {path}，新版本为 {published?.CurrentVersion}。");
            }
            catch (Exception ex) { ShowError("恢复历史版本失败", ex); }
            finally { UploadButton.IsEnabled = GenerateManifest.IsEnabled = VersionMenu.IsEnabled = true; }
        }

        private async void GenerateManifestButton_Click(object sender, RoutedEventArgs e)
        {
            if (!GenerateManifest.IsEnabled) return;
            var folder = FolderPathTextBox.Text;
            if (string.IsNullOrWhiteSpace(folder))
            {
                MessageBox.Show("请先选择一个文件夹。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            UploadButton.IsEnabled = GenerateManifest.IsEnabled = false;
            try
            {
                await Task.Run(() => ManifestGenerator.GenerateManifest(folder, Path.Combine(folder, "manifest.json")));
                MessageBox.Show("清单已成功生成。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ShowError("生成清单时出错", ex);
            }
            finally
            {
                UploadButton.IsEnabled = GenerateManifest.IsEnabled = true;
            }
        }

        private void FolderPathTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            CurrentProject.ProjectPath = FolderPathTextBox.Text;
        }

        private void RemoteURLText_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            CurrentProject.ProjectRemoteUrl = RemoteURLText.Text.Replace('\\', '/');
        }

        private static (List<string> Files, long TotalBytes) PrepareUpload(
            LauncherDownloader downloader, string projectPath, string manifestPath, Manifest? remote)
        {
            var local = downloader.LoadLocalManifest(manifestPath)
                ?? throw new InvalidDataException("本地清单为空，请重新生成。");
            var pending = local.GetDifferenceFile(remote)
                .Where(file => !file.Path.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(file => file.Path.Replace('\\', '/'), file => file.Size, StringComparer.Ordinal);
            var files = new List<string>(pending.Count + 1);
            if (local.Files.Count == 0) throw new InvalidDataException("不能发布空目录。");
            if (pending.Count == 0)
            {
                if (remote == null || remote.Files.Count == local.Files.Count) return (files, 0);
                // 只有文件被移除，也需要发布新清单。
                files.Add(manifestPath);
                return (files, new FileInfo(manifestPath).Length);
            }

            long totalBytes = 0;
            foreach (var file in Directory.EnumerateFiles(projectPath, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(projectPath, file).Replace('\\', '/');
                if (!pending.Remove(relative, out var size)) continue;
                if (new FileInfo(file).Length != size)
                    throw new InvalidDataException($"文件大小已变化，请重新生成清单：{relative}");
                files.Add(file);
                totalBytes += size;
                if (pending.Count == 0) break;
            }

            if (pending.Count > 0)
                throw new FileNotFoundException($"清单中的文件已缺失，请重新生成清单：{pending.Keys.First()}");

            // 服务端收到清单就会对外提供新版本，因此最后单独上传清单。
            files.Add(manifestPath);
            return (files, totalBytes + new FileInfo(manifestPath).Length);
        }

        private async void Upload(object sender, RoutedEventArgs e)
        {
            if (!UploadButton.IsEnabled) return;
            var projectPath = CurrentProject.ProjectPath ?? string.Empty;
            var remotePath = CurrentProject.ProjectRemoteUrl ?? string.Empty;
            if (!ValidateUpload(projectPath, remotePath, out var manifestPath)) return;

            // 获取远程清单也是上传流程的一部分，整个流程使用点击时的项目配置。
            var isFree = IsFreeCheckBox.IsChecked == true;
            var required = RequireUpdate.IsChecked == true;
            if (!int.TryParse(RolloutText.Text, out var rollout) || rollout is < 0 or > 100)
            {
                MessageBox.Show("发布比例必须是 0 到 100 的整数。");
                return;
            }
            var generation = ++_uploadGeneration;
            UploadButton.IsEnabled = GenerateManifest.IsEnabled = false;
            string currentFile = "";
            try
            {
                GetConfig(out var hotUpdateApi, out var apiKey);

                using var downloader = new LauncherDownloader();
                UpdateProgressUI("检查差异文件…", 0);
                var remoteManifest = await downloader.LoadRemoteManifestAsync(hotUpdateApi, remotePath, apiKey);
                if (rollout < 100 && remoteManifest?.SupportsRollout != true)
                    throw new InvalidOperationException("灰度发布需先全量发布稳定版本，且服务端须支持灰度。");
                if (remoteManifest is { RolloutPercent: < 100 })
                    throw new InvalidOperationException("请在管理页扩大灰度比例或回滚当前版本，再发布新版本。");
                var (filesToUpload, totalBytes) = await Task.Run(() =>
                    PrepareUpload(downloader, projectPath, manifestPath, remoteManifest));
                if (filesToUpload.Count == 0)
                {
                    if (required || rollout < 100)
                    {
                        MessageBox.Show("没有新版本。请在管理页调整当前版本的最低启动要求。");
                        return;
                    }
                    if (remoteManifest?.PublishedFree is bool publishedFree && publishedFree != isFree)
                    {
                        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                        {
                            ["cmd"] = "setaccess", ["apiKey"] = apiKey,
                            ["targetPath"] = remotePath, ["isFree"] = isFree.ToString()
                        });
                        using var result = await httpClient.PostAsync(hotUpdateApi, form);
                        result.EnsureSuccessStatusCode();
                        UpdateProgressUI("访问权限已更新", 100);
                        MessageBox.Show("已更新免费访问设置，未重新上传文件。", "信息", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    UpdateProgressUI("没有差异文件", 0);
                    MessageBox.Show("没有检测到差异文件，无需上传。", "信息", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                int totalFiles = filesToUpload.Count;
                long totalUploadedBytes = 0; // 已完成批次的字节总数
                int completedFilesCount = 0; // 已完成批次的文件总数

                // 按批次上传
                for (int batchStart = 0; batchStart < filesToUpload.Count; batchStart += batchSize)
                {
                    var batchFiles = filesToUpload.Skip(batchStart).Take(batchSize).ToList();

                    // 预存当前批次内每个文件的长度，用于回调中精准计算文件完成数
                    var batchFileLengths = batchFiles.ToDictionary(
                        f => Path.GetRelativePath(projectPath, f).Replace("\\", "___"),
                        f => new FileInfo(f).Length
                    );

                    using var content = new MultipartFormDataContent();
                    content.Add(new StringContent(apiKey), "apiKey");
                    content.Add(new StringContent(remotePath), "targetPath");
                    content.Add(new StringContent("Upload"), "cmd");
                    content.Add(new StringContent(isFree ? "" : "123"), "isFree");
                    content.Add(new StringContent(required.ToString()), "required");
                    content.Add(new StringContent(rollout.ToString()), "rollout");

                    // 追踪当前批次内部各文件的实时进度
                    var fileUploadProgresses = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();

                    foreach (var file in batchFiles)
                    {
                        string relativePath = Path.GetRelativePath(projectPath, file).Replace("\\", "___");
                        currentFile = file;

                        var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);

                        // 使用自定义 ProgressStreamContent 实现流式监听
                        var fileStreamContent = new ProgressStreamContent(fs, (args) =>
                        {
                            // 更新当前文件进度
                            fileUploadProgresses[relativePath] = args.Transferred;

                            // 计算当前 batch 的总已读
                            long currentBatchRead = fileUploadProgresses.Values.Sum();
                            long currentTotalTransferred = totalUploadedBytes + currentBatchRead;

                            // 精准计算文件完成数：当前 batch 中已读完的文件 + 历史已完成 batch
                            int currentBatchCompleted = fileUploadProgresses.Count(kvp =>
                                batchFileLengths.ContainsKey(kvp.Key) && kvp.Value >= batchFileLengths[kvp.Key]);

                            int displayFileCount = Math.Min(completedFilesCount + currentBatchCompleted, totalFiles);

                            // 计算百分比
                            var percent = Math.Min(99f, (float)currentTotalTransferred / totalBytes * 100f);

                            // 更新 UI
                            string statusText = $"总进度：{MathF.Ceiling(percent)}% | " +
                                               $"文件：{displayFileCount}/{totalFiles} | " +
                                               $"大小：{FormatBytes(currentTotalTransferred)} / {FormatBytes(totalBytes)}";

                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (generation == _uploadGeneration) UpdateProgressUI(statusText, percent);
                            }));
                        });

                        fileStreamContent.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data")
                        {
                            Name = "files",
                            FileName = relativePath
                        };
                        content.Add(fileStreamContent);
                    }

                    // 执行上传
                    using var response = await httpClient.PostAsync(hotUpdateApi, content);

                    if (!response.IsSuccessStatusCode)
                    {
                        string respMsg = await response.Content.ReadAsStringAsync();
                        throw new HttpRequestException($"文件上传失败: {response.ReasonPhrase}\n{respMsg}");
                    }

                    // 批次完成，更新基数
                    totalUploadedBytes += batchFiles.Sum(f => new FileInfo(f).Length);
                    completedFilesCount += batchFiles.Count;
                }

                ++_uploadGeneration;
                RequireUpdate.IsChecked = false;
                RolloutText.Text = "100";
                UpdateProgressUI($"上传完成：{totalFiles} 个文件", 100);
                MessageBox.Show($"上传完成，总文件 {totalFiles} 个，差异文件 {totalFiles - 1} 个。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ++_uploadGeneration;
                UpdateProgressUI("上传失败", 0);
                ShowError(string.IsNullOrEmpty(currentFile) ? "检查上传文件时发生错误" : $"上传失败（{currentFile}）", ex);
            }
            finally
            {
                UploadButton.IsEnabled = GenerateManifest.IsEnabled = true;
            }
        }
        private void UpdateProgressUI(string text, float percent)
        {
            ProgressTextBlock.Text = text;
            progressBar.Value = percent;
        }
        private string FormatBytes(long bytes)
        {
            string[] Suffix = { "B", "KB", "MB", "GB", "TB" };
            int i;
            double dblSByte = bytes;
            for (i = 0; i < Suffix.Length && bytes >= 1024; i++, bytes /= 1024)
            {
                dblSByte = bytes / 1024.0;
            }
            // 保留两位小数，如果 i=0(B) 则不保留小数
            return $"{(i == 0 ? dblSByte : dblSByte.ToString("0.00"))} {Suffix[i]}";
        }
        private static bool ValidateUpload(string projectPath, string remotePath, out string manifestPath)
        {
            manifestPath = string.Empty;
            if (string.IsNullOrWhiteSpace(projectPath))
            {
                MessageBox.Show("请先选择项目文件夹。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            if (string.IsNullOrWhiteSpace(remotePath))
            {
                MessageBox.Show("请先设置远程服务器地址。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            manifestPath = Path.Combine(projectPath, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                MessageBox.Show("manifest.json 不存在，请先生成清单。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            return true;
        }

        #endregion

        #region 辅助方法

        private static void GetConfig(out string hotUpdateApi, out string apiKey)
        {
            var setting = LauncherPackerSetting.GetPackerSetting();
            hotUpdateApi = setting?.hotUpdateApi ?? throw new System.Exception("配置文件中未定义 hotUpdateApi");
            apiKey = setting?.apiKey ?? throw new System.Exception("配置文件中未定义 apiKey");
        }

        private static void ShowError(string message, System.Exception ex)
        {
            MessageBox.Show($"{message}: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private class DisposableList<T> : List<T>, System.IDisposable where T : System.IDisposable
        {
            public void Dispose()
            {
                foreach (var item in this) item.Dispose();
                Clear();
            }
        }

        #endregion

        private void IsFreeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            CurrentProject.IsFree = IsFreeCheckBox.IsChecked ?? false;
        }
    }
    public class ProgressArgs
    {
        public long Transferred { get; set; } // 已传输字节
        public long Total { get; set; }       // 总字节
    }
}
