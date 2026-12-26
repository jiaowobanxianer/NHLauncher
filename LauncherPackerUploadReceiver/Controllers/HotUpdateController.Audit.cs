using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LauncherPakcerUploadReceiver.Controllers;

public partial class HotUpdateController
{
    private async Task<IActionResult> AuditPageAsync(long? before)
    {
        if (before is <= 0) return BadRequest("无效的日志位置。");
        var query = _db.ManagementAudits.AsNoTracking();
        if (before.HasValue) query = query.Where(a => a.Id < before.Value);
        var entries = await query.OrderByDescending(a => a.Id).Take(31).ToListAsync(HttpContext.RequestAborted);
        foreach (var entry in entries) entry.OccurredUtc = DateTime.SpecifyKind(entry.OccurredUtc, DateTimeKind.Utc);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { entries = entries.Take(30), more = entries.Count > 30 });
    }

    private async Task WriteAuditAsync(AdminIdentity admin, string cmd, string? path, string? subject, string detail, int status)
    {
        // 只记录明确定义的业务字段。不要序列化表单、密钥、密码、文件或兑换结果。
        static string Limit(string? s, int length)
        {
            if (s == null) return "";
            s = s.Replace('\n', ' ').Replace('\r', ' ');
            if (s.Length <= length) return s;
            return s[..(char.IsHighSurrogate(s[length - 1]) ? length - 1 : length)];
        }

        try
        {
            // 不提交动作失败后可能仍被跟踪的实体，也不受客户端中途断开影响。
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ManagementAudits (OccurredUtc, Actor, Role, Operation, Target, Subject, Detail, Status)
                VALUES ({DateTime.UtcNow}, {admin.Name}, {admin.Role}, {Limit(cmd,32)}, {Limit(path,1024)},
                        {Limit(subject,255)}, {Limit(detail,160)}, {status})
                """);
        }
        catch (Exception ex)
        {
            // 主业务可能已经成功，不应让调用方误以为失败而重复发布或发码。
            _logger?.LogError("管理审计写入失败。操作 {Operation} 执行人 {Actor} 状态 {Status} 原因 {Reason}",
                Limit(cmd, 32), admin.Name, status, ex.GetType().Name);
        }
    }
}
