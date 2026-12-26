using Launcher.Shared;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace LauncherHotupdate.Core
{
    public partial class LauncherUpdateManager : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly CookieContainer _cookieContainer;
        private readonly Uri _endpoint;
        private readonly string _authFilePath;
        private static readonly string endpointSaveFile = Path.Combine(AppContext.BaseDirectory, "launcher_endpoint.txt");
        public static bool HasInternet(string host = "223.5.5.5", int timeout = 2000)
        {
            try
            {
                using var ping = new Ping();
                var reply = ping.Send(host, timeout); // Google DNS
                return reply.Status == IPStatus.Success;
            }
            catch
            {
                return false;
            }
        }
        public static async Task<bool> HasInternetAsync(string host = "223.5.5.5", int timeout = 2000)
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, timeout);
                return reply.Status == IPStatus.Success;
            }
            catch
            {
                return false;
            }
        }
        public HttpClient HttpClient => _httpClient;
        public string Endpoint => _endpoint.ToString();

        private static Uri ReadEndpoint()
        {
            if (!File.Exists(endpointSaveFile))
                File.WriteAllText(endpointSaveFile, "http://localhost:5000/Hotupdate");

            return new Uri(File.ReadAllText(endpointSaveFile).Trim());
        }

        public LauncherUpdateManager() : this(ReadEndpoint(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NHLauncher")) { }

        public LauncherUpdateManager(Uri endpoint, string appData)
        {
            _endpoint = endpoint;
            _cookieContainer = new CookieContainer();
            var handler = new HttpClientHandler { CookieContainer = _cookieContainer, UseCookies = true };
            _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };

            Directory.CreateDirectory(appData);
            _authFilePath = Path.Combine(appData, "auth.json");

            // 初始化 Cookie
            var authData = LoadAuthData();
            if (!string.IsNullOrEmpty(authData?.Token))
                _cookieContainer.Add(new Cookie("LauncherAuth", authData.Token) { Domain = _endpoint.Host, Path = "/" });
        }

        #region 登录 / 登出 / 验证

        public async Task<(string? error, string? token)> LoginAsync(string userName, string password)
        {
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
                return ("非法的用户名或密码", null);

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var form = BuildForm("login", ("userName", userName), ("password", PasswordHelper.HashPasswordClient(password)));
                using var resp = await _httpClient.PostAsync(_endpoint, form, cts.Token);
                var content = await resp.Content.ReadAsStringAsync();

                if (!resp.IsSuccessStatusCode)
                    return ($"登录失败，状态码 {resp.StatusCode}, 内容: {content}", null);

                var cookie = GetCookieFromContainer() ?? TryParseCookie(resp);
                if (!string.IsNullOrEmpty(cookie))
                {
                    SaveAuthData(userName, cookie);
                    return (null, cookie);
                }
                return ("登录失败，未收到认证信息", null);
            }
            catch (TaskCanceledException) { return ("登录请求超时（服务未启动或网络问题）", null); }
            catch (Exception ex) { return ($"登录异常：{ex.Message}", null); }
        }

        public (string? error, string? token) Login(string userName, string password)
            => LoginAsync(userName, password).GetAwaiter().GetResult();

        public async Task<string> LogoutAsync()
        {
            var authData = LoadAuthData();
            if (!string.IsNullOrEmpty(authData?.Token))
                UpdateAuthCookie(authData.Token);

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var form = BuildForm("logout");
                using var resp = await _httpClient.PostAsync(_endpoint, form, cts.Token);
                var content = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode)
                    return $"Logout失败，状态码 {resp.StatusCode}, 内容: {content}";
            }
            catch (TaskCanceledException) { return "Logout请求超时"; }
            catch (Exception ex) { return $"Logout异常：{ex.Message}"; }
            finally { DeleteAuthData(); }

            return "成功";
        }

        public void Logout() => LogoutAsync().GetAwaiter().GetResult();

        public Task<(bool isLoggedIn, string? userName)> IsLoggedIn(CancellationToken token = default)
            => VerifyAsync(token);

        public async Task<(bool, string?)> VerifyAsync(CancellationToken token = default)
        {
            var session = await GetSessionAsync(token).ConfigureAwait(false);
            return (session.state == SessionState.Online, session.account);
        }

        public enum SessionState { Invalid, Online, Unreachable }

        public async Task<(SessionState state, string? account)> GetSessionAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var authData = LoadAuthData();
            if (authData == null || string.IsNullOrEmpty(authData.Token)) return (SessionState.Invalid, null);
            try
            {
                UpdateAuthCookie(authData.Token);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                using var form = BuildForm("verify");
                using var resp = await _httpClient.PostAsync(_endpoint, form, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode) return (SessionState.Online, authData.UserName);
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                    ClearOfflineAccess();
                return (SessionState.Invalid, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
            {
                return (SessionState.Unreachable, authData.UserName);
            }
            catch { return (SessionState.Invalid, null); }
        }

        public async Task<(string? error, List<Project>? projects)> GetProjectsAsync()
        {
            var authData = LoadAuthData();
            if (string.IsNullOrEmpty(authData?.Token)) return ("未登录或登录信息丢失", null);

            UpdateAuthCookie(authData.Token);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var form = BuildForm("getprojects");
                using var resp = await _httpClient.PostAsync(_endpoint, form, cts.Token);

                if (!resp.IsSuccessStatusCode)
                {
                    if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                        ClearOfflineAccess();
                    return ($"获取项目失败：{resp.StatusCode}", null);
                }

                var json = await resp.Content.ReadAsStringAsync();
                var wrapper = JsonConvert.DeserializeObject<ProjectWrapper>(json);
                if (wrapper?.Projects == null)
                    return ("服务端未返回项目列表，请稍后重试。", null);
                PruneOfflineAccess(wrapper.Projects);
                return (null, wrapper.Projects);
            }
            catch (TaskCanceledException) { return ("请求超时（服务未启动或网络异常）", null); }
            catch (Exception ex) { return ($"异常：{ex.Message}", null); }
        }

        public async Task<string?> RedeemAsync(string code)
        {
            var auth = LoadAuthData();
            if (string.IsNullOrEmpty(auth?.Token)) return "请先登录。";
            UpdateAuthCookie(auth.Token);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var form = BuildForm("redeem", ("code", code.Trim()));
            using var response = await _httpClient.PostAsync(_endpoint, form, cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return null;
            if (response.StatusCode == HttpStatusCode.Conflict || response.StatusCode == HttpStatusCode.BadRequest)
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return "兑换失败，请检查登录状态和服务端版本。";
        }

        public Task ReportLaunchAsync(LauncherSetting setting) => ReportActivityAsync(setting, "launch");

        internal async Task ReportActivityAsync(LauncherSetting setting, string activity)
        {
            // 仅在已登录的目录项目完成操作后上报一次。旧服务或网络异常不影响使用。
            if (setting.CatalogId == null || setting.API != Endpoint) return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var form = BuildForm("activity", ("targetPath", setting.RemotePath), ("activity", activity));
                using var response = await _httpClient.PostAsync(_endpoint, form, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException ||
                ex is InvalidOperationException || ex is IOException) { }
        }

        private class ProjectWrapper { public List<Project>? Projects { get; set; } }

        public void Dispose() => _httpClient.Dispose();

        #endregion

        #region 文件存储 / Auth管理

        private class AuthData
        {
            public string UserName = "";
            public string Token = "";
            public DateTime SaveTimeUtc;

            public AuthData() { }
            public AuthData(string userName, string token, DateTime saveTimeUtc)
            {
                UserName = userName;
                Token = token;
                SaveTimeUtc = saveTimeUtc;
            }
        }

        private void SaveAuthData(string userName, string token)
        {
            var json = JsonConvert.SerializeObject(new AuthData(userName, token, DateTime.UtcNow));
            File.WriteAllText(_authFilePath, json);
        }

        private AuthData? LoadAuthData()
        {
            if (!File.Exists(_authFilePath)) return null;
            try { return JsonConvert.DeserializeObject<AuthData>(File.ReadAllText(_authFilePath)); }
            catch { return null; }
        }

        private void DeleteAuthData()
        {
            ClearOfflineAccess();
            if (File.Exists(_authFilePath))
            {
                try { File.Delete(_authFilePath); } catch { }
            }
        }

        #endregion

        #region 工具 / 私有方法

        private MultipartFormDataContent BuildForm(string cmd, params (string name, string value)[] fields)
        {
            var form = new MultipartFormDataContent { { new StringContent(cmd), "cmd" } };
            foreach (var (name, value) in fields)
                form.Add(new StringContent(value), name);
            return form;
        }
        [Obsolete]
        private void SetAuthCookie(string token) => UpdateAuthCookie(token);
        private void UpdateAuthCookie(string token)
        {
            // 1. 清理旧 Header 防止干扰（虽然不推荐混用，但为了兼容性先清空）
            _httpClient.DefaultRequestHeaders.Remove("Cookie");

            // 2. 更新 CookieContainer
            var uri = new Uri(_endpoint.Scheme + "://" + _endpoint.Host);

            // 清除容器中现有的旧 Cookie
            var existingCookies = _cookieContainer.GetCookies(uri);
            foreach (Cookie co in existingCookies)
            {
                if (co.Name == "LauncherAuth") co.Expired = true;
            }

            // 如果 token 不为空，则注入新的
            if (!string.IsNullOrEmpty(token))
            {
                _cookieContainer.Add(new Cookie("LauncherAuth", token)
                {
                    Domain = _endpoint.Host,
                    Path = "/"
                });
            }
        }
        private string? GetCookieFromContainer()
        {
            try
            {
                var uri = new UriBuilder(_endpoint.Scheme, _endpoint.Host).Uri;
                foreach (Cookie c in _cookieContainer.GetCookies(uri))
                    if (c.Name.Equals("LauncherAuth", StringComparison.OrdinalIgnoreCase))
                        return c.Value;
            }
            catch { }
            return null;
        }

        private string? TryParseCookie(HttpResponseMessage resp)
        {
            if (resp.Headers.TryGetValues("Set-Cookie", out var vals))
            {
                foreach (var c in vals)
                {
                    if (c.StartsWith("LauncherAuth="))
                        return c.Split('=')[1].Split(';')[0];
                }
            }
            return null;
        }

        #endregion
    }
}
