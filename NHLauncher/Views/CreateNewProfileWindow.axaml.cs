using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using LauncherHotupdate.Core;
using NHLauncher.Other;
using NHLauncher.ViewModels;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace NHLauncher
{
    public partial class CreateNewProfileWindow : Window
    {
        private readonly LauncherSetting _setting;
        private readonly ObservableCollection<LauncherSettingWrapper> _settings;
        private readonly MainViewModel _mainViewModel;
        private readonly LauncherSettingWrapper? _currentWrapper;

        public CreateNewProfileViewModel ViewModel { get; }
        public CreateNewProfileWindow(ObservableCollection<LauncherSettingWrapper> settings, MainViewModel vm)
        {
            InitializeComponent();
            _setting = LauncherSetting.CreateInstance();
            _settings = settings;
            _mainViewModel = vm;
            ViewModel = new CreateNewProfileViewModel(_setting);
            DataContext = ViewModel;
        }

        public CreateNewProfileWindow(ObservableCollection<LauncherSettingWrapper> settings, LauncherSettingWrapper current, MainViewModel vm)
        {
            InitializeComponent();
            _setting = LauncherSetting.CreateInstance();
            _settings = settings;
            _mainViewModel = vm;
            _currentWrapper = current;

            // 复制旧配置内容
            CopySetting(current.Setting, _setting);

            ViewModel = new CreateNewProfileViewModel(_setting);
            DataContext = ViewModel;
        }

        /// <summary>
        /// 从 source 复制到 target。
        /// </summary>
        private static void CopySetting(LauncherSetting source, LauncherSetting target)
        {
            target.Platform = source.Platform;
            target.ProjectId = source.ProjectId;
            target.AppName = source.AppName;
            target.ServerBaseUrl = source.ServerBaseUrl;
            target.UseCdn = source.UseCdn;
            target.API = source.API;
            target.RemotePath = source.RemotePath;
        }

        private void SaveButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            // 检查项目 ID 是否冲突
            if (_settings.Any(x => x != _currentWrapper && x.Setting.ProjectId == _setting.ProjectId))
            {
                ValidationMessage.Text = "项目 ID 已存在，请换一个名称。";
                return;
            }

            if (!_setting.TryGetLocalPath(out _))
            {
                ValidationMessage.Text = "请填写相对目录，例如 MyGame/Win。";
                return;
            }

            var newWrapper = new LauncherSettingWrapper(
                _mainViewModel.SelectSetting,
                _mainViewModel.DeleteSetting,
                _mainViewModel.ModifySetting,
                _mainViewModel.RepairSetting,
                _mainViewModel.OpenFolder,
                _setting);

            if (_currentWrapper != null)
            {
                // 修改现有项：直接替换而非删除再插入
                int index = _settings.IndexOf(_currentWrapper);
                if (index >= 0)
                {
                    _settings[index] = newWrapper;
                    if (_mainViewModel.CurrentSettingIndex == index)
                        _mainViewModel.RefreshSelectedProject();
                }
            }
            else
            {
                // 新增项
                _settings.Add(newWrapper);
                if (_mainViewModel.CurrentSettingIndex < 0)
                    _mainViewModel.CurrentSettingIndex = _settings.Count - 1;
            }

            SettingHelper.SaveSetting(_settings);
            Close(ViewModel);
        }

        private void CancelButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            Close(ViewModel);
        }
    }
}
