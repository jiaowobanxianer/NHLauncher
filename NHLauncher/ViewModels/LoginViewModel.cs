using CommunityToolkit.Mvvm.ComponentModel;
using System;
using Avalonia.Controls;
using System.Threading.Tasks;
using LauncherHotupdate.Core;

namespace NHLauncher.ViewModels
{
    public partial class LoginViewModel : ViewModelBase
    {
        [ObservableProperty] private string? userName = "";

        [ObservableProperty] private string? password = "";
        [ObservableProperty] private bool loginInProgress;
        [ObservableProperty] private string? loginError;
        public ContentControl? owner;
        public Action<string>? OnLoginSuccess { get; set; }
        public Action? OnCancel { get; set; }
        public LauncherUpdateManager? manager;

        public async Task LoginCommand()
        {
            if (LoginInProgress) return;
            var account = UserName;
            var secret = Password;
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(secret))
            {
                LoginError = "用户名或密码不能为空。";
                return;
            }

            LoginError = null;
            LoginInProgress = true;
            try
            {
                var (error, token) = await SignInAsync(account, secret);
                if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(token))
                {
                    LoginError = error ?? "登录失败，请重试。";
                    return;
                }
            }
            catch (Exception ex)
            {
                LoginError = $"登录失败：{ex.Message}";
                return;
            }
            finally
            {
                LoginInProgress = false;
            }

            OnLoginSuccess?.Invoke(account);
            (owner as Window)?.Close();
        }

        private async Task<(string? error, string? token)> SignInAsync(string account, string secret)
        {
            if (manager != null) return await manager.LoginAsync(account, secret);

            // 通过 XAML 加载的独立窗口仅在提交表单时读取登录配置。
            using var standalone = new LauncherUpdateManager();
            return await standalone.LoginAsync(account, secret);
        }

        public void CancelCommand()
        {
            OnCancel?.Invoke();
            (owner as Window)?.Close();
        }
    }
}
