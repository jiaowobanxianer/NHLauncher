using LauncherPakcerUploadReceiver.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LauncherPakcerUploadReceiver
{
    // 设计时 DbContext 工厂，用于 EF CLI 生成迁移
    public class LauncherDbContextFactory : IDesignTimeDbContextFactory<LauncherDbContext>
    {
        public LauncherDbContext CreateDbContext(string[] args)
        {
            var optionsBuilder = new DbContextOptionsBuilder<LauncherDbContext>();

            // 只指定迁移的 SQL 方言和模型，无需连接业务数据库。
            var config = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true)
                .AddEnvironmentVariables().Build();
            optionsBuilder.UseMySql(config.GetConnectionString("DefaultConnection") ?? "Server=127.0.0.1;Database=launcherdb;", new MySqlServerVersion(new Version(5, 7, 44)));

            return new LauncherDbContext(optionsBuilder.Options);
        }
    }
}
