using System;
using System.Collections.Generic;
using System.IO;

namespace LauncherHotupdate.Core
{
    internal static class LauncherInstall
    {
        // 随包更新器会复制并删除整个输入目录。只交给它本次清单中允许安装的文件。
        internal static void Start(string source, Manifest manifest, Action<string> startUpdater)
        {
            var package = Path.Combine(source, ".install-" + Guid.NewGuid().ToString("N"));
            var moved = new List<string>();
            var folders = new Stack<string>();
            try
            {
                foreach (var file in manifest.Files)
                {
                    var path = file.Path.Replace('\\', '/');
                    if (!LauncherSetting.IsRelativePath(path))
                        throw new InvalidDataException($"启动器更新路径无效：{path}");
                    if (IsProtected(path)) continue;
                    Transfer(path);
                }

                if (moved.Count == 0) throw new InvalidDataException("没有可安装的启动器文件。");
                Transfer("manifest.json");
                startUpdater(package);
            }
            catch
            {
                // 创建安装目录或启动更新器失败时，保留已下载的文件供下次校验。
                foreach (var path in moved)
                    File.Move(Path.Combine(package, path), Path.Combine(source, path));
                while (folders.Count > 0)
                    Directory.Delete(folders.Pop());
                throw;
            }

            void Transfer(string path)
            {
                var target = Path.Combine(package, path);
                CreateFolder(Path.GetDirectoryName(target)!);
                File.Move(Path.Combine(source, path), target);
                moved.Add(path);
            }

            void CreateFolder(string directory)
            {
                if (Directory.Exists(directory)) return;
                if (directory != package) CreateFolder(Path.GetDirectoryName(directory)!);
                Directory.CreateDirectory(directory);
                folders.Push(directory);
            }
        }

        private static bool IsProtected(string path) =>
            path.Equals("setting.json", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("update_error.log", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("NHLauncher.Updater.exe", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("Games/", StringComparison.OrdinalIgnoreCase);
    }
}
