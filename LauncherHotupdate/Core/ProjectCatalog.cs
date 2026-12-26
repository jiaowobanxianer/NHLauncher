using Launcher.Shared;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LauncherHotupdate.Core
{
    public static class ProjectCatalog
    {
        public static List<LauncherSetting> Merge(IEnumerable<LauncherSetting> saved, IEnumerable<Project> projects,
            string account, string endpoint)
        {
            var entries = saved.ToList();
            var result = entries.Where(x => x.CatalogId == null).ToList();
            var names = new HashSet<string>(result.Select(x => x.ProjectId), StringComparer.OrdinalIgnoreCase);
            var paths = new HashSet<string>(result.Select(x => Normalize(x.RemotePath)), StringComparer.OrdinalIgnoreCase);
            var existing = entries.Where(x => x.CatalogId > 0 && x.CatalogAccount == account && x.API == endpoint)
                .GroupBy(x => x.CatalogId!.Value).ToDictionary(group => group.Key, group => group.First());
            var ids = new HashSet<int>();
            foreach (var project in projects)
            {
                if (project == null || string.IsNullOrWhiteSpace(project.ProjectName))
                    throw new InvalidOperationException("项目列表包含无效的应用。");
                var path = Normalize(project.TargetPath);
                if (!LauncherSetting.IsRelativePath(path)) throw new InvalidOperationException("项目目录无效。");
                if ((project.Id > 0 && !ids.Add(project.Id)) || !paths.Add(path)) continue;
                var name = project.ProjectName;
                var setting = existing.TryGetValue(project.Id, out var previous)
                    ? previous.Copy() : LauncherSetting.CreateInstance();
                var label = previous?.ProjectId ?? name;
                if (!names.Add(label))
                {
                    label = name + " (" + path + ")";
                    for (var i = 2; !names.Add(label); i++) label = name + " (" + path + ") " + i;
                }
                setting.ProjectId = label;
                setting.CatalogId = project.Id;
                setting.CatalogAccount = account;
                setting.CatalogName = name;
                setting.Listing = project.Listing;
                if (!string.IsNullOrWhiteSpace(project.Listing?.Platform)) setting.Platform = project.Listing!.Platform!;
                setting.API = endpoint;
                setting.RemotePath = path;
                if (previous == null) setting.UseCdn = false;
                result.Add(setting);
            }
            return result;
        }

        private static string Normalize(string? path) => (path ?? "").Replace('\\', '/').TrimEnd('/');
    }
}
