using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LauncherPackerUploadReceiver.Migrations
{
    /// <inheritdoc />
    public partial class ChannelActivity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChannelActivities",
                columns: table => new
                {
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    DayUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Downloads = table.Column<int>(type: "int", nullable: false),
                    Launches = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelActivities", x => new { x.ProjectId, x.DayUtc, x.UserId });
                    table.ForeignKey(
                        name: "FK_ChannelActivities_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChannelActivities_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelActivities_UserId",
                table: "ChannelActivities",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChannelActivities");
        }
    }
}
