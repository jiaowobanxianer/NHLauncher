using Avalonia.Data.Converters;
using NHLauncher.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace NHLauncher.Other
{
    public class LauncherButtonStateToTextConverter : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value switch
            {
                MainViewModel.LauncherButtonState.Download => "下载",
                MainViewModel.LauncherButtonState.Resume => "继续安装",
                MainViewModel.LauncherButtonState.Launch => "启动",
                MainViewModel.LauncherButtonState.Update => "更新",
                MainViewModel.LauncherButtonState.RequiredUpdate => "必须更新",
                MainViewModel.LauncherButtonState.RestoreStable => "恢复稳定版",
                MainViewModel.LauncherButtonState.OfflineLaunch => "离线启动",
                MainViewModel.LauncherButtonState.Checking => "检查中…",
                MainViewModel.LauncherButtonState.Retry => "重新检查",
                _ => "启动"
            };
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value switch
            {
                "下载"  => MainViewModel.LauncherButtonState.Download,
                "继续安装" => MainViewModel.LauncherButtonState.Resume,
                "启动"  => MainViewModel.LauncherButtonState.Launch,
                "更新"  => MainViewModel.LauncherButtonState.Update,
                _ => MainViewModel.LauncherButtonState.Launch
            };
        }
    }

}
