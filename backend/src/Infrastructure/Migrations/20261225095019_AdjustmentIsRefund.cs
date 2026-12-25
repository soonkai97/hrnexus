using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HRNexus.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AdjustmentIsRefund : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsRefund",
                table: "PayrollAdjustments",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Until now a negative number of days was what made a correction a refund.
            migrationBuilder.Sql("UPDATE \"PayrollAdjustments\" SET \"IsRefund\" = TRUE WHERE \"Days\" < 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsRefund",
                table: "PayrollAdjustments");
        }
    }
}
