using Avalonia;
using Avalonia.Controls;
using LauncherHotupdate.Core;
using NHLauncher.Other;
using NHLauncher.ViewModels;
using System.Collections.ObjectModel;
using System.Linq;

namespace NHLauncher
{
    public partial class CreateNewProfileWindow : Window
    {
        private readonly LauncherSetting _setting;
        private readonly ObservableCollection<LauncherSettingWrapper>? _settings;
        private readonly MainViewModel? _mainViewModel;
        private readonly LauncherSettingWrapper? _currentWrapper;

        public CreateNewProfileViewModel ViewModel { get; }

        public CreateNewProfileWindow() : this(LauncherSetting.CreateInstance()) { }

        private CreateNewProfileWindow(LauncherSetting draft)
        {
            InitializeComponent();
            _setting = draft;
            ViewModel = new CreateNewProfileViewModel(_setting);
            DataContext = ViewModel;
        }

        public CreateNewProfileWindow(ObservableCollection<LauncherSettingWrapper> settings, MainViewModel vm)
            : this(settings, null, vm) { }

        public CreateNewProfileWindow(ObservableCollection<LauncherSettingWrapper> settings,
            LauncherSettingWrapper? current, MainViewModel vm)
            : this(current?.Setting.Copy() ?? LauncherSetting.CreateInstance())
        {
            _settings = settings;
            _mainViewModel = vm;
            _currentWrapper = current;
        }

        private void SaveButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_setting.ProjectId))
            {
                ValidationMessage.Text = "请填写项目 ID。";
                return;
            }

            if (_settings?.Any(x => x != _currentWrapper && x.Setting.ProjectId == _setting.ProjectId) == true)
            {
                ValidationMessage.Text = "项目 ID 已存在，请换一个名称。";
                return;
            }

            if (!_setting.TryGetLocalPath(out _))
            {
                ValidationMessage.Text = "请填写相对目录，例如 MyGame/Win。";
                return;
            }

            // 独立对话框只返回草稿，由调用方决定是否保存。
            if (_mainViewModel == null || _settings == null)
            {
                Close(ViewModel);
                return;
            }

            if (_mainViewModel.Downloading)
            {
                ValidationMessage.Text = "下载队列正在运行，请在结束后保存。";
                return;
            }

            if (_mainViewModel.UninstallPromptVisible)
            {
                ValidationMessage.Text = "请先完成或取消卸载。";
                return;
            }

            var newWrapper = new LauncherSettingWrapper(
                _mainViewModel.SelectSetting,
                _mainViewModel.DeleteSetting,
                _mainViewModel.ModifySetting,
                _mainViewModel.RepairSetting,
                _mainViewModel.OpenFolder,
                _mainViewModel.RequestUninstall,
                _setting);

            if (_currentWrapper != null)
            {
                int index = _settings.IndexOf(_currentWrapper);
                if (index < 0)
                {
                    ValidationMessage.Text = "项目已被修改或删除，请重新打开。";
                    return;
                }
                _settings[index] = newWrapper;
                if (_mainViewModel.CurrentSettingIndex == index)
                    _mainViewModel.RefreshSelectedProject();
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
