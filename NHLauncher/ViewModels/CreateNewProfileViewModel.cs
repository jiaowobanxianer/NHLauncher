using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LauncherHotupdate.Core;
using NHLauncher.Other;

namespace NHLauncher.ViewModels
{
    public partial class CreateNewProfileViewModel : ViewModelBase
    {
        private LauncherSetting _setting;

        public CreateNewProfileViewModel()
        { 
            _setting = LauncherSetting.CreateInstance();
        }
        public CreateNewProfileViewModel(LauncherSetting setting)
        {
            _setting = setting;
        }
        public string ProjectId
        {
            get => _setting.ProjectId;
            set
            {
                if (_setting.ProjectId != value)
                {
                    _setting.ProjectId = value;
                    OnPropertyChanged(nameof(ProjectId));
                    OnPropertyChanged(nameof(AppName)); // AppName依赖ProjectId
                }
            }
        }

        public string Platform
        {
            get => _setting.Platform;
            set
            {
                if (_setting.Platform != value)
                {
                    _setting.Platform = value;
                    OnPropertyChanged(nameof(Platform));
                }
            }
        }

        public string AppName
        {
            get => _setting.AppName;
            set
            {
                if (_setting.AppName != value)
                {
                    _setting.AppName = value;
                    OnPropertyChanged(nameof(AppName));
                }
            }
        }
        public bool UseCDN
        {
            get => _setting.UseCdn;
            set
            {
                if (_setting.UseCdn != value)
                {
                    _setting.UseCdn = value;
                    OnPropertyChanged(nameof(UseCDN));
                }
            }
        }
        public string ServerBaseUrl
        {
            get => _setting.ServerBaseUrl;
            set
            {
                if (_setting.ServerBaseUrl != value)
                {
                    _setting.ServerBaseUrl = value;
                    OnPropertyChanged(nameof(ServerBaseUrl));
                }
            }
        }
        public string API
        {
            get => _setting.API;
            set
            {
                if (_setting.API != value)
                {
                    _setting.API = value;
                    OnPropertyChanged(nameof(API));
                }
            }
        }
        public string RemotePath
        {
            get => _setting.RemotePath;
            set
            {
                if (value == _setting.RemotePath) return;
                _setting.RemotePath = value;
                OnPropertyChanged(nameof(RemotePath));
                OnPropertyChanged(nameof(LocalPath));
                OnPropertyChanged(nameof(ManifestFile));
            }
        }

        public string LocalPath => _setting.TryGetLocalPath(out var path) ? path : string.Empty;
        public string ManifestFile => _setting.TryGetLocalPath(out _) ? _setting.ManifestFile : string.Empty;

        public LauncherSetting GetUnderlyingSetting() => _setting;
    }
}
