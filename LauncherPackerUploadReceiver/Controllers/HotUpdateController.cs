using Launcher.Shared;
using LauncherPakcerUploadReceiver.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LauncherPakcerUploadReceiver.Controllers
{
    [Route("[controller]")]
    [ApiController]
    public partial class HotUpdateController : ControllerBase
    {
        private readonly UploadSettings _settings;
        private readonly LauncherDbContext _db;
        private readonly ILogger<HotUpdateController>? _logger;

        public HotUpdateController(IOptions<UploadSettings> options, LauncherDbContext db,
            Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null, ILogger<HotUpdateController>? logger = null)
        {
            _logger = logger;
            _cache = cache;
            _settings = options.Value;
            _db = db;
        }

        [RequestSizeLimit(2_000_000_000)]
        [HttpPost]
        public async Task<IActionResult> HandleCommand(
            [FromForm] string cmd,
            [FromForm] string? targetPath,
            [FromForm] List<IFormFile>? files,
            [FromForm] string? apiKey,
            [FromForm] string? userName,
            [FromForm] string? password,
            [FromForm] string? projectNames,
            [FromForm] string? isFree,
            [FromForm] string? version = null,
            [FromForm] string? currentVersion = null,
            [FromForm] int? days = null,
            [FromForm] string? code = null,
            [FromForm] string? listing = null,
            [FromForm] bool? required = null,
            [FromForm] int? rollout = null,
            [FromForm] string? activity = null,
            [FromForm] long? before = null,
            [FromForm] int? keep = null,
            [FromForm] string? confirmation = null,
            [FromForm] long offset = 0)
        {
            if (string.IsNullOrWhiteSpace(cmd))
                return BadRequest("缺少 cmd 参数");

            cmd = cmd.ToLowerInvariant();
            switch (cmd)
            {
                case "login": return await HandleLoginAsync(userName, password);
                case "logout": return await HandleLogoutAsync();
                case "verify": return await HandleVerifyAsync();
                case "getprojects": return await HandleGetProjectsAsync();
                case "activity": return await RecordActivityAsync(targetPath ?? "", activity);
                case "redeem": return await RedeemAsync(code);
                case "download": return await DownloadAsync(targetPath ?? "", version, offset);
                case "getmanifest" when string.IsNullOrEmpty(apiKey):
                    return await GetProjectManifestAsync(targetPath ?? "", false);
            }

            var admin = _settings.Authenticate(apiKey);
            if (admin == null) return Unauthorized("管理密钥无效");
            var status = 500;
            try
            {
                if (!admin.Allows(cmd))
                {
                    status = 403;
                    return StatusCode(status, "当前管理员无权进行此操作。");
                }
                IActionResult result = cmd switch
                {
                    "audit" => await AuditPageAsync(before),
                    "previewcleanup" or "cleanup" => await CleanupAsync(targetPath ?? "", keep, cmd == "cleanup", confirmation),
                    "register" => await HandleRegisterAsync(userName, password),
                    "setaccess" => await SetAccessAsync(targetPath, isFree),
                    "givepower" => await ChangeAccessAsync(userName, projectNames, grant: true, days),
                    "revokepower" => await ChangeAccessAsync(userName, projectNames, grant: false),
                    "issuecode" => await IssueCodeAsync(targetPath, days),
                    "overview" => await OverviewAsync(admin),
                    "metrics" => await MetricsAsync(targetPath ?? "", days ?? 7),
                    "setlisting" => await SetListingAsync(targetPath ?? "", listing),
                    "getmanifest" => await GetProjectManifestAsync(targetPath ?? "", true),
                    "upload" => await UploadAsync(targetPath ?? "", files, isFree ?? "", required == true, rollout ?? 100, admin),
                    "setminimum" => await SetPolicyAsync(targetPath ?? "", currentVersion, required, null),
                    "rollout" => await SetPolicyAsync(targetPath ?? "", currentVersion, null, rollout),
                    "releases" => await ReleaseHistoryAsync(targetPath ?? "", false, null, null),
                    "rollback" => await ReleaseHistoryAsync(targetPath ?? "", true, version, currentVersion),
                    _ => BadRequest($"未知命令: {cmd}")
                };
                status = result switch
                {
                    ObjectResult o => o.StatusCode ?? 200,
                    StatusCodeResult r => r.StatusCode,
                    _ => 200
                };
                return result;
            }
            finally
            {
                if (status == 403 || cmd is "register" or "setaccess" or "givepower" or "revokepower" or
                    "issuecode" or "setlisting" or "upload" or "setminimum" or "rollout" or "rollback" or "cleanup")
                {
                    var detail = cmd switch
                    {
                        "givepower" or "issuecode" => days.HasValue ? $"{days} 天" : "永久",
                        "setaccess" => bool.TryParse(isFree, out var free) ? (free ? "免费" : "需授权") : "",
                        "setminimum" => required == true ? $"最低版本 {currentVersion}" : "解除版本限制",
                        "rollout" => $"{currentVersion} · {rollout}%",
                        "cleanup" => $"保留最近 {keep} 版",
                        "rollback" => $"{currentVersion} → {version}",
                        "upload" when files?.Any(f => f.FileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) == true
                            => $"发布 {rollout ?? 100}%{(required == true ? " · 强制" : "")}",
                        "upload" => $"暂存 {files?.Count ?? 0} 个文件",
                        _ => ""
                    };
                    await WriteAuditAsync(admin, cmd, cmd is "givepower" or "revokepower" ? projectNames : targetPath,
                        cmd is "givepower" or "revokepower" or "register" ? userName : null, detail, status);
                }
            }
        }

        #region 用户注册 / 登录 / 权限

        private async Task<IActionResult> HandleRegisterAsync(string? userName, string? password)
        {
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
                return BadRequest("用户名或密码不能为空");

            if (await _db.Users.AnyAsync(u => u.UserName == userName))
                return Conflict("用户名已存在");

            var (serverHash, salt) = PasswordHelper.HashPassword(password);

            var user = new UserAccount
            {
                UserName = userName,
                PasswordHash = serverHash,
                Salt = salt,
                CreatedAt = DateTime.UtcNow
            };

            _db.Users.Add(user);
            await _db.SaveChangesAsync();
            return Ok(new { message = "注册成功" });
        }

        private async Task<IActionResult> HandleLoginAsync(string? userName, string? clientHash)
        {
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(clientHash))
                return BadRequest("用户名或密码不能为空");

            var user = await _db.Users.FirstOrDefaultAsync(u => u.UserName == userName);
            if (user == null) return Unauthorized("用户名不存在");
            if (!PasswordHelper.VerifyPassword(clientHash, user.PasswordHash, user.Salt))
                return Unauthorized("用户名或密码错误");

            string token = Guid.NewGuid().ToString("N");
            var expire = DateTime.UtcNow.AddDays(7);

            _db.UserSessions.Add(new UserSession { Token = token, UserId = user.Id, ExpireUtc = expire });
            await _db.SaveChangesAsync();

            Response.Cookies.Append("LauncherAuth", token, new CookieOptions
            {
                HttpOnly = true,
                Secure = false,
                SameSite = SameSiteMode.Strict,
                Expires = expire
            });

            return Ok(new { message = "登录成功", user = userName, expireUtc = expire });
        }

        private async Task<IActionResult> ChangeAccessAsync(string? userName, string? projectNames, bool grant, int? days = null)
        {
            if (days is <= 0 or > 3650) return BadRequest("授权天数应为 1 到 3650，留空表示永久。");
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(projectNames))
                return BadRequest("用户名或项目名不能为空");

            var user = await _db.Users.FirstOrDefaultAsync(u => u.UserName == userName);
            if (user == null) return NotFound("用户不存在");

            var projects = projectNames.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (projects.Length == 0) return BadRequest("请选择项目");
            var resolved = new HashSet<int>();
            foreach (var projectName in projects.Distinct())
            {
                var path = projectName.Replace('\\', '/').TrimEnd('/');
                var matches = await _db.Projects.Where(p => path.Contains("/")
                    ? p.TargetPath.Replace("\\", "/") == path : p.ProjectName == projectName)
                    .Select(p => p.Id).Take(2).ToArrayAsync();
                if (matches.Length == 0) return NotFound($"找不到项目 {projectName}");
                if (matches.Length > 1) return BadRequest($"项目 {projectName} 有多个版本，请指定完整路径，例如 {projectName}/Win。");
                resolved.Add(matches[0]);
            }
            var now = DateTime.UtcNow;
            var targets = resolved.ToArray();
            var active = await ActiveGrants(user.Id, now).Where(x => targets.Contains(x.ProjectId)).ToListAsync();
            if (!grant)
            {
                user.AccessibleProjectIds = user.AccessibleProjectIds.Except(targets).ToList();
                foreach (var record in active) record.RevokedUtc = now;
            }
            else
            {
                var permanent = user.AccessibleProjectIds.Concat(active.Where(x => !x.ExpiresUtc.HasValue)
                    .Select(x => x.ProjectId)).ToHashSet();
                if (days.HasValue && permanent.Overlaps(targets))
                    return BadRequest("项目已有永久授权。如需改为限时，请先撤销永久授权。");
                foreach (var id in targets.Where(id => !permanent.Contains(id)))
                {
                    var until = days.HasValue ? now.AddDays(days.Value) : (DateTime?)null;
                    var previous = active.Where(x => x.ProjectId == id).ToList();
                    if (until.HasValue && previous.Any(x => x.ExpiresUtc >= until.Value.AddMinutes(-1))) continue;
                    foreach (var record in previous) record.RevokedUtc = now;
                    _db.ProjectGrants.Add(new ProjectGrant
                    {
                        UserId = user.Id, ProjectId = id, CreatedUtc = now, GrantedUtc = now,
                        DurationDays = days, ExpiresUtc = until
                    });
                }
            }
            await _db.SaveChangesAsync();

            return Ok(new { granted = grant, userName, project = projectNames, days });
        }

        private IQueryable<ProjectGrant> ActiveGrants(int userId, DateTime now)
            => _db.ProjectGrants.Where(g => g.UserId == userId && g.RevokedUtc == null &&
                (g.ExpiresUtc == null || g.ExpiresUtc > now));

        private async Task<IActionResult> SetListingAsync(string path, string? json)
        {
            if (!TryNormalize(ref path) || string.IsNullOrWhiteSpace(json)) return BadRequest("缺少项目路径或应用资料。");
            if (!await _db.Projects.AnyAsync(p => p.TargetPath == path)) return NotFound("项目尚未发布。");
            ProjectListing? data;
            try { data = Newtonsoft.Json.JsonConvert.DeserializeObject<ProjectListing>(json); }
            catch (Newtonsoft.Json.JsonException) { return BadRequest("应用资料格式无效。"); }
            if (data?.OfflineHours is < 0 or > 168) return BadRequest("离线时长应为 0 到 168 小时。");
            if (data == null || data.DisplayName?.Length > 80 || data.Channel?.Length > 40 ||
                data.Platform?.Length > 40 || data.Notice?.Length > 1000 || data.Summary?.Length > 1000)
                return BadRequest("请检查名称、平台、渠道、简介和公告的长度。");
            await Store(path).SaveListingAsync(data, HttpContext.RequestAborted);
            return Ok(new { message = "应用资料已保存" });
        }

        private async Task LoadListingsAsync(List<Project> projects)
        {
            foreach (var project in projects)
            {
                var path = project.TargetPath;
                if (TryNormalize(ref path)) project.Listing = await Store(path).ListingAsync(HttpContext.RequestAborted);
            }
        }

        private async Task<IActionResult> OverviewAsync(AdminIdentity admin)
        {
            var now = DateTime.UtcNow;
            var projects = await _db.Projects.AsNoTracking().OrderBy(x => x.ProjectName).ThenBy(x => x.TargetPath).ToListAsync();
            await LoadListingsAsync(projects);
            var accounts = await _db.Users.CountAsync();
            var trials = await _db.ProjectGrants.CountAsync(g => g.UserId != null && g.RevokedUtc == null && g.ExpiresUtc > now);
            var redeemed = await _db.ProjectGrants.CountAsync(g => g.UserId != null && g.CodeDigest != null);
            var pending = await _db.ProjectGrants.CountAsync(g => g.UserId == null && g.CodeDigest != null && g.RevokedUtc == null);
            Response.Headers.CacheControl = "no-store";
            return Ok(new { accounts, trials, redeemed, pending, projects, admin });
        }

        private static string CodeDigest(string code)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(code)));

        private async Task<IActionResult> IssueCodeAsync(string? targetPath, int? days)
        {
            if (days is <= 0 or > 3650) return BadRequest("授权天数应为 1 到 3650，留空表示永久。");
            var project = await _db.Projects.SingleOrDefaultAsync(p => p.TargetPath == targetPath);
            if (project == null) return NotFound("请指定完整项目路径。");
            if (project.IsFreeAccess) return BadRequest("免费项目无需兑换码。");
            var code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            _db.ProjectGrants.Add(new ProjectGrant
            {
                ProjectId = project.Id, DurationDays = days, CreatedUtc = DateTime.UtcNow, CodeDigest = CodeDigest(code)
            });
            await _db.SaveChangesAsync();
            Response.Headers.CacheControl = "no-store";
            return Ok(new { code, days, project.TargetPath });
        }

        private async Task<IActionResult> RedeemAsync(string? code)
        {
            var user = await GetUserFromTokenAsync();
            if (user == null) return Unauthorized("请先登录。");
            code = code?.Trim().Replace("-", "").ToUpperInvariant();
            if (code?.Length != 32 || !code.All(Uri.IsHexDigit)) return BadRequest("兑换码格式无效。");
            var digest = CodeDigest(code);
            var grant = await _db.ProjectGrants.AsNoTracking().SingleOrDefaultAsync(g => g.CodeDigest == digest);
            if (grant == null || grant.UserId != null || grant.RevokedUtc != null)
                return BadRequest("兑换码已使用或无效。");
            var project = await _db.Projects.SingleAsync(p => p.Id == grant.ProjectId);
            var now = DateTime.UtcNow;
            if (project.IsFreeAccess || user.AccessibleProjectIds.Contains(project.Id) ||
                await ActiveGrants(user.Id, now).AnyAsync(g => g.ProjectId == project.Id))
                return Conflict("此项目已可访问，兑换码未消耗。");

            var until = grant.DurationDays.HasValue ? now.AddDays(grant.DurationDays.Value) : (DateTime?)null;
            var changed = await _db.ProjectGrants
                .Where(g => g.Id == grant.Id && g.UserId == null && g.RevokedUtc == null)
                .ExecuteUpdateAsync(update => update.SetProperty(g => g.UserId, user.Id)
                    .SetProperty(g => g.GrantedUtc, now).SetProperty(g => g.ExpiresUtc, until));
            if (changed != 1) return Conflict("兑换码已使用或无效。");
            return Ok(new { message = $"已获得 {project.ProjectName} 的访问权限。", expiresUtc = until });
        }

        private async Task<IActionResult> SetAccessAsync(string? targetPath, string? isFree)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || !bool.TryParse(isFree, out var value))
                return BadRequest("请指定项目路径和有效的免费标记");
            var project = await _db.Projects.SingleOrDefaultAsync(p => p.TargetPath == targetPath);
            if (project == null) return NotFound("项目尚未发布");
            project.IsFreeAccess = value;
            await _db.SaveChangesAsync();
            return Ok(new { isFree = value });
        }

        private async Task<IActionResult> HandleGetProjectsAsync()
        {
            var user = await GetUserFromTokenAsync();
            if (user == null) return Unauthorized("未登录或登录已过期");

            var ids = user.AccessibleProjectIds.ToArray();
            var active = ActiveGrants(user.Id, DateTime.UtcNow);
            var projects = await _db.Projects
                .Where(p => p.IsFreeAccess || ids.Contains(p.Id) || active.Any(g => g.ProjectId == p.Id))
                .OrderBy(p => p.Id)
                .AsNoTracking().ToListAsync();
            await LoadListingsAsync(projects);

            return Ok(new { message = projects.Count > 0 ? $"共 {projects.Count} 个项目" : "该用户暂无项目", projects });
        }

        private async Task<IActionResult> HandleLogoutAsync()
        {
            if (Request.Cookies.TryGetValue("LauncherAuth", out var token))
            {
                var session = await _db.UserSessions.FirstOrDefaultAsync(s => s.Token == token);
                if (session != null) _db.UserSessions.Remove(session);
                Response.Cookies.Delete("LauncherAuth");
                await _db.SaveChangesAsync();
            }
            return Ok(new { message = "已登出" });
        }

        private async Task<IActionResult> HandleVerifyAsync()
        {
            var user = await GetUserFromTokenAsync();
            return user != null ? Ok(new { valid = true, user = user.UserName }) : Unauthorized(new { valid = false });
        }

        private async Task<UserAccount?> GetUserFromTokenAsync()
        {
            if (!Request.Cookies.TryGetValue("LauncherAuth", out var token)) return null;

            var session = await _db.UserSessions.Include(s => s.User).FirstOrDefaultAsync(s => s.Token == token);
            if (session == null || session.ExpireUtc <= DateTime.UtcNow)
            {
                if (session != null) _db.UserSessions.Remove(session);
                await _db.SaveChangesAsync();
                return null;
            }

            return session.User;
        }

        #endregion

        #region 文件操作

        private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache? _cache;

        private async Task<IActionResult> GetProjectManifestAsync(string targetPath, bool management)
        {
            if (!TryNormalize(ref targetPath)) return BadRequest("项目路径无效");
            int? bucket = null;
            UserAccount? user = null;
            if (!management)
            {
                user = await GetUserFromTokenAsync();
                if (user == null) return Unauthorized("未登录或登录已过期");
                if (await AccessibleProjectAsync(user, targetPath) != targetPath) return StatusCode(403, "无权访问该项目");
                bucket = LauncherPackerUploadReceiver.Services.ReleaseStore.Bucket(targetPath, user.Id);
            }

            var store = Store(targetPath);
            if (System.IO.File.Exists(store.Current))
            {
                var project = await _db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.TargetPath == targetPath);
                var token = HttpContext.RequestAborted;
                var (message, rolloutActive, stable) = bucket.HasValue
                    ? await store.ReadForUserAsync(bucket.Value, token) : (await store.ReadAsync(token), false, false);
                DateTime? offlineUntilUtc = null;
                if (user != null && project != null && await store.ListingAsync(token) is { OfflineHours: > 0 and <= 168 } listing)
                    offlineUntilUtc = await OfflineUntilAsync(project, user, listing.OfflineHours);
                return Ok(new { hasManifest = true, isFree = project?.IsFreeAccess, supportsRollout = true,
                    rolloutActive, stable, offlineUntilUtc, message });
            }

            return Ok(new { hasManifest = false, message = "该项目未上传manifest" });
        }

        private async Task<DateTime?> OfflineUntilAsync(Project project, UserAccount user, int hours)
        {
            var now = DateTime.UtcNow;
            var cookie = Request.Cookies["LauncherAuth"];
            var session = await _db.UserSessions.Where(s => s.UserId == user.Id && s.Token == cookie)
                .Select(s => s.ExpireUtc).FirstOrDefaultAsync();
            var end = now.AddHours(hours);
            if (session < end) end = session;
            if (!project.IsFreeAccess && !user.AccessibleProjectIds.Contains(project.Id))
            {
                var grants = await ActiveGrants(user.Id, now).Where(g => g.ProjectId == project.Id)
                    .Select(g => g.ExpiresUtc).ToListAsync();
                if (grants.Count == 0) return null;
                if (!grants.Contains(null) && grants.Max() is DateTime expiry && expiry < end) end = expiry;
            }
            return end > now ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : null;
        }

        private async Task<IActionResult> SetPolicyAsync(string path, string? version, bool? required, int? rollout)
        {
            if (!TryNormalize(ref path) || (required == null && rollout == null)) return BadRequest("请指定项目和更新策略。");
            var store = Store(path);
            if (!System.IO.File.Exists(store.Current)) return NotFound("项目尚未发布");
            try
            {
                var current = await store.EditCurrentAsync(version, m =>
                {
                    if (required.HasValue) m.MinimumVersion = required.Value ? m.Version : null;
                    if (rollout is int percent)
                    {
                        if (percent < m.RolloutPercent || percent > 100)
                            throw new InvalidDataException("只能扩大灰度比例，停止发布请回滚到稳定版本。");
                        m.RolloutPercent = percent;
                        if (percent == 100) m.StableVersion = null;
                    }
                }, HttpContext.RequestAborted);
                return Ok(new { minimumVersion = current.MinimumVersion, rollout = current.RolloutPercent });
            }
            catch (InvalidDataException ex) { return BadRequest(ex.Message); }
            catch (IOException) { return Conflict("版本目录正忙，请刷新后重试。"); }
        }

        private async Task<IActionResult> UploadAsync(string targetPath, List<IFormFile>? files, string? isFree, bool required, int rollout, AdminIdentity admin)
        {
            if (rollout is < 0 or > 100) return BadRequest("灰度比例应在 0 到 100 之间。");
            if (files == null || files.Count == 0) return BadRequest("没有文件上传");
            if (!TryNormalize(ref targetPath)) return BadRequest("项目路径无效");

            var store = Store(targetPath);
            var token = HttpContext.RequestAborted;
            var index = files.Where(f => f.FileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)).ToList();
            if (index.Count > 1) return BadRequest("请只提交一份清单");
            foreach (var file in files.Except(index))
            {
                await using var stream = file.OpenReadStream();
                try { await store.StageAsync(stream, token); }
                catch (IOException) { return Conflict("发布目录正忙或无法写入，请稍后重试。"); }
            }
            if (index.Count == 0) return Ok(new { message = "文件已暂存", count = files.Count });

            try
            {
                using var reader = new StreamReader(index[0].OpenReadStream());
                var manifest = LauncherPackerUploadReceiver.Services.ReleaseStore.Parse(await reader.ReadToEndAsync(token));
                await using var transaction = await _db.Database.BeginTransactionAsync(token);
                await store.PublishAsync(manifest, async () =>
                {
                    var project = await _db.Projects.SingleOrDefaultAsync(p => p.TargetPath == targetPath, token);
                    if (project == null)
                    {
                        project = new Project { ProjectName = targetPath.Split('/')[0], TargetPath = targetPath };
                    }
                    var free = string.IsNullOrEmpty(isFree) || string.Equals(isFree, "true", StringComparison.OrdinalIgnoreCase);
                    if (!admin.Allows("setaccess") && project.IsFreeAccess != free)
                        throw new InvalidDataException("发布人员不能更改免费状态，请先由运营管理员设置访问权限。");
                    if (project.Id == 0) _db.Projects.Add(project);
                    project.IsFreeAccess = free;
                    await _db.SaveChangesAsync(token);
                }, token, required: required, rollout: rollout);
                await transaction.CommitAsync();
                return Ok(new { message = "发布成功", manifest.Version });
            }
            catch (Newtonsoft.Json.JsonException) { return BadRequest("清单不是有效的 JSON"); }
            catch (InvalidDataException ex) { return BadRequest(ex.Message); }
            catch (IOException) { return Conflict("发布目录正忙或无法写入，请检查后重试。"); }
        }

        private async Task<IActionResult> CleanupAsync(string targetPath, int? keep, bool apply, string? confirmation)
        {
            if (!TryNormalize(ref targetPath) || keep == null || (apply && string.IsNullOrWhiteSpace(confirmation)))
                return BadRequest("请选择保留数量并预览清理范围。");
            var store = Store(targetPath);
            if (!System.IO.File.Exists(store.Current) || !await _db.Projects.AnyAsync(p => p.TargetPath == targetPath))
                return NotFound("项目尚未发布。");
            try
            {
                var plan = await store.CleanupAsync(keep.Value, apply, confirmation, HttpContext.RequestAborted);
                return Ok(plan);
            }
            catch (InvalidDataException ex) { return BadRequest(ex.Message); }
            catch (Newtonsoft.Json.JsonException) { return BadRequest("当前或历史版本清单损坏，已取消清理。"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Conflict("存储目录正忙或不可写，请重新预览。");
            }
        }

        private async Task<IActionResult> ReleaseHistoryAsync(string targetPath, bool rollback,
            string? version, string? currentVersion)
        {
            if (!TryNormalize(ref targetPath)) return BadRequest("项目路径无效");
            var store = Store(targetPath);
            if (!System.IO.File.Exists(store.Current)) return NotFound("项目尚未发布");
            var token = HttpContext.RequestAborted;
            try
            {
                if (rollback)
                    return Ok(new { currentVersion = await store.RollbackAsync(version, currentVersion, token) });
                var current = LauncherPackerUploadReceiver.Services.ReleaseStore.Parse(await store.ReadAsync(token));
                return Ok(new { currentVersion = current.Version, minimumVersion = current.MinimumVersion,
                    rollout = current.RolloutPercent, stableVersion = current.StableVersion, versions = store.ArchivedVersions() });
            }
            catch (Newtonsoft.Json.JsonException) { return BadRequest("历史清单格式无效"); }
            catch (InvalidDataException ex) { return BadRequest(ex.Message); }
            catch (IOException) { return Conflict("版本目录正忙或无法读取，请重试。"); }
        }

        private async Task<IActionResult> DownloadAsync(string targetPath, string? version, long offset)
        {
            var user = await GetUserFromTokenAsync();
            if (user == null) return Unauthorized("未登录或登录已过期");
            if (!TryNormalize(ref targetPath)) return BadRequest("文件路径无效");
            var project = await AccessibleProjectAsync(user, targetPath);
            if (project == null || project.Length >= targetPath.Length) return StatusCode(403, "无权访问该项目");
            var relative = targetPath[(project.Length + 1)..];
            var bucket = LauncherPackerUploadReceiver.Services.ReleaseStore.Bucket(project, user.Id);
            var path = await Store(project).ResolveAsync(relative, version, bucket, HttpContext.RequestAborted);
            if (path == null || !System.IO.File.Exists(path)) return NotFound("文件不存在");
            if (offset == 0) return File(System.IO.File.OpenRead(path), "application/octet-stream", Path.GetFileName(relative));
            var stream = System.IO.File.OpenRead(path);
            if (offset < 0 || offset >= stream.Length)
            {
                Response.Headers.ContentRange = $"bytes */{stream.Length}";
                stream.Dispose();
                return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }
            return new ResumeResult(stream, offset);
        }

        // 下载接口使用 POST，显式返回所请求的后半段。旧客户端仍收到完整文件。
        private sealed class ResumeResult(FileStream stream, long offset) : IActionResult
        {
            public async Task ExecuteResultAsync(ActionContext context)
            {
                await using var source = stream;
                var response = context.HttpContext.Response;
                source.Position = offset;
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.ContentType = "application/octet-stream";
                response.ContentLength = source.Length - offset;
                response.Headers.ContentRange = $"bytes {offset}-{source.Length - 1}/{source.Length}";
                await source.CopyToAsync(response.Body, context.HttpContext.RequestAborted);
            }
        }

        private async Task<string?> AccessibleProjectAsync(UserAccount user, string path)
        {
            var ancestors = new List<string> { path };
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                ancestors.Add(path[..i]);
            var project = await _db.Projects.AsNoTracking()
                .Where(p => ancestors.Contains(p.TargetPath.Replace("\\", "/").Trim('/')))
                .OrderByDescending(p => p.TargetPath.Length)
                .Select(p => new { p.Id, p.TargetPath, p.IsFreeAccess }).FirstOrDefaultAsync();
            return project != null && (project.IsFreeAccess || user.AccessibleProjectIds.Contains(project.Id) ||
                await ActiveGrants(user.Id, DateTime.UtcNow).AnyAsync(g => g.ProjectId == project.Id))
                ? project.TargetPath.Replace('\\', '/').Trim('/') : null;
        }

        private static bool TryNormalize(ref string path)
        {
            path = path.Replace('\\', '/').TrimEnd('/');
            return !Path.IsPathRooted(path) && !path.Contains(':') && path.Split('/').All(part =>
                !string.IsNullOrWhiteSpace(part) && part.TrimEnd(' ', '.') == part &&
                !part.Equals(".nh-releases", StringComparison.OrdinalIgnoreCase));
        }

        private LauncherPackerUploadReceiver.Services.ReleaseStore Store(string path)
            => new(Path.Combine(Directory.GetParent(Program.ContentRootPath!)!.FullName, path), _cache);
        #endregion
    }

    public partial class UploadSettings
    {
        public string ApiKey { get; set; } = string.Empty;
    }
}
