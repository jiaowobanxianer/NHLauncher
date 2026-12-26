using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;

namespace LauncherHotupdate.Core
{
    public class LauncherSetting
    {
        /// <summary>
        /// 应用项目ID
        /// </summary>
        public string ProjectId { get; set; } = "DemoProject";
        // 没有来源标识的是用户手动添加的项目，旧配置也按本地项目保留。
        public int? CatalogId { get; set; }
        public string? CatalogAccount { get; set; }
        public string? CatalogName { get; set; }
        public Launcher.Shared.ProjectListing? Listing { get; set; }
        /// <summary>
        /// 应用平台，默认为Win
        /// </summary>
        public string Platform { get; set; } = "Win";
        private string? _appName;
        /// <summary>
        /// 应用程序文件名，默认为项目ID加.exe后缀
        /// </summary>
        public string AppName
        {
            get => _appName ?? $"{CatalogName ?? ProjectId}.exe";
            set => _appName = value;
        }
        /// <summary>
        /// 应用图标文件名，应与项目ID同名且为PNG格式且放在同级目录下
        /// </summary>
        public string AppIcon
        {
            get => $"{CatalogName ?? ProjectId}.png";
        }
        /// <summary>
        /// 是否使用CDN进行下载
        /// </summary>
        public bool UseCdn { get; set; } = false;
        /// <summary>
        /// CDN地址
        /// </summary>
        public string ServerBaseUrl { get; set; } = "http://Hotupdate.example.com";
        /// <summary>
        /// API,如果使用的是LauncherPakcerUploadReceiver则后缀为/HotUpdate
        /// </summary>
        public string API { get; set; } = "http://Hotupdate.example.com/HotUpdate";
        public string RemotePath { get; set; } = "";
        [JsonIgnore]
        public string LocalPath => TryGetLocalPath(out var path)
            ? path : throw new InvalidOperationException("请为项目配置有效的相对目录 RemotePath。");
        [JsonIgnore]
        public string ManifestFile => Path.Combine(LocalPath, "manifest.json");
        internal const string PendingName = ".nhlauncher.pending";
        [JsonIgnore]
        public bool InstallationPending => TryGetLocalPath(out var path) && File.Exists(Path.Combine(path, PendingName));

        public bool TryGetLocalPath(out string path)
        {
            path = string.Empty;
            var relative = (RemotePath ?? "").Replace('\\', '/').TrimEnd('/');
            if (!IsRelativePath(relative)) return false;

            path = Path.Combine(AppContext.BaseDirectory, "Games", relative.Replace('/', Path.DirectorySeparatorChar));
            return true;
        }

        public bool SharesInstallationFolderWith(LauncherSetting other)
        {
            if (!TryGetLocalPath(out var first) || !other.TryGetLocalPath(out var second)) return false;
            var left = Path.GetFullPath(first) + Path.DirectorySeparatorChar;
            var right = Path.GetFullPath(second) + Path.DirectorySeparatorChar;
            return left.StartsWith(right, StringComparison.OrdinalIgnoreCase) ||
                   right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsRelativePath(string path)
            => !string.IsNullOrWhiteSpace(path) && !path.Contains(':') &&
               path.Split('/').All(part => !string.IsNullOrWhiteSpace(part) && part.TrimEnd(' ', '.').Length > 0);

        private LauncherSetting() { }

        // 配置字段均为值类型或字符串，保留自动推导应用文件名的状态。
        public LauncherSetting Copy() => (LauncherSetting)MemberwiseClone();

        public static LauncherSetting CreateInstance()
        {
            var template = Path.Combine(AppContext.BaseDirectory, "launcherSetting.template.json");
            try
            {
                if (File.Exists(template))
                    return JsonConvert.DeserializeObject<LauncherSetting>(File.ReadAllText(template)) ?? new LauncherSetting();
            }
            catch (Exception ex)
            {
                throw new Exception("解析 launcherSetting.template.json 失败,请检查模板格式", ex);
            }
            return new LauncherSetting();
        }
    }
}
