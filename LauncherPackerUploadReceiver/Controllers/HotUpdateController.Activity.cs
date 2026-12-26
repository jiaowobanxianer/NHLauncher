using LauncherPakcerUploadReceiver.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LauncherPakcerUploadReceiver.Controllers;

public partial class HotUpdateController
{
    private async Task<IActionResult> RecordActivityAsync(string path, string? activity)
    {
        if (activity is not ("launch" or "download") || !TryNormalize(ref path))
            return BadRequest("无效的应用活动。");
        var user = await GetUserFromTokenAsync();
        if (user == null) return Unauthorized("请重新登录。");
        if (await AccessibleProjectAsync(user, path) != path) return StatusCode(403, "无权访问该项目");
        var token = HttpContext.RequestAborted;
        var id = await _db.Projects.Where(p => p.TargetPath == path).Select(p => p.Id).SingleAsync(token);
        var today = DateTime.UtcNow.Date;
        var downloads = activity == "download" ? 1 : 0;
        var launches = activity == "launch" ? 1 : 0;
        Task<int> Increment() => _db.ChannelActivities
            .Where(a => a.ProjectId == id && a.UserId == user.Id && a.DayUtc == today)
            .ExecuteUpdateAsync(change => change
                .SetProperty(a => a.Downloads, a => a.Downloads + downloads)
                .SetProperty(a => a.Launches, a => a.Launches + launches), token);

        if (await Increment() == 0)
        {
            var entry = _db.ChannelActivities.Add(new ChannelActivity
            {
                ProjectId = id, UserId = user.Id, DayUtc = today, Downloads = downloads, Launches = launches
            });
            try { await _db.SaveChangesAsync(token); }
            catch (DbUpdateException)
            {
                // 同一账号首次并发上报时，另一请求可能刚创建了当天的记录。
                entry.State = EntityState.Detached;
                if (await Increment() != 1) throw;
            }
        }
        return NoContent();
    }

    private async Task<IActionResult> MetricsAsync(string path, int days, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(_apiKey) || apiKey != _apiKey) return Unauthorized("管理密钥无效。");
        if (days is not (1 or 7 or 30) || !TryNormalize(ref path))
            return BadRequest("请选择有效渠道及 1、7 或 30 天。");
        var token = HttpContext.RequestAborted;
        var id = await _db.Projects.Where(p => p.TargetPath == path).Select(p => (int?)p.Id).SingleOrDefaultAsync(token);
        if (id == null) return NotFound("项目尚未发布。");
        var today = DateTime.UtcNow.Date;
        var from = today.AddDays(1 - days);
        var rows = _db.ChannelActivities.AsNoTracking().Where(a =>
            a.ProjectId == id.Value && a.DayUtc >= from && a.DayUtc <= today);
        var totals = await rows.GroupBy(a => a.ProjectId).Select(g => new
        {
            Downloads = g.Sum(a => (long)a.Downloads), Launches = g.Sum(a => (long)a.Launches)
        }).SingleOrDefaultAsync(token);
        var active = await rows.Where(a => a.Launches > 0).Select(a => a.UserId).Distinct().CountAsync(token);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { days, fromUtc = from, downloads = totals?.Downloads ?? 0, launches = totals?.Launches ?? 0, active });
    }
}
