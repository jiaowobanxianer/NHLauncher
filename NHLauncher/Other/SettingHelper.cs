
using System;
using System.IO;
using Newtonsoft.Json;
using LauncherHotupdate.Core;
using System.Collections.Generic;
using NHLauncher.ViewModels;
using System.Collections.ObjectModel;
using System.Linq;

namespace NHLauncher.Other
{

    public static class SettingHelper
    {
        private static readonly string SettingFile = Path.Combine(AppContext.BaseDirectory, "setting.json");

        public static List<LauncherSetting> LoadOrCreateSetting()
        {
            List<LauncherSetting> setting;

            if (File.Exists(SettingFile))
            {
                try
                {
                    var json = File.ReadAllText(SettingFile);
                    setting = JsonConvert.DeserializeObject<List<LauncherSetting>>(json) ?? new List<LauncherSetting>();
                }
                catch
                {
                    // 文件损坏或解析失败时，使用默认设置
                    setting = new List<LauncherSetting>();
                }
            }
            else
            {
                // 文件不存在，创建默认设置
                setting = new List<LauncherSetting>();
                SaveSetting(setting);
            }

            return setting;
        }

        public static void SaveSetting(List<LauncherSetting> setting)
        {
            var json = JsonConvert.SerializeObject(setting, Formatting.Indented);
            var temp = Path.Combine(AppContext.BaseDirectory, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, SettingFile, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
        }
        public static void SaveSetting(List<LauncherSettingWrapper> setting)
        {
            SaveSetting(setting.ConvertAll(x => x.Setting));
        }
        public static void SaveSetting(ObservableCollection<LauncherSettingWrapper> setting)
        {
            SaveSetting(setting.Select(x => x.Setting).ToList());
        }
    }

}
