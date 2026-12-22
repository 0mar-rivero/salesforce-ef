using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Demo.Migrations
{
    /// <inheritdoc />
    public partial class SecondChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Hours__c",
                table: "EfDemoWorkItem__c");

            migrationBuilder.AddColumn<decimal>(
                name: "Estimate__c",
                table: "EfDemoWorkItem__c",
                type: "Number(6,1)",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Code__c",
                table: "EfDemoProject__c",
                type: "Text(80)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "Text(40)",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Estimate__c",
                table: "EfDemoWorkItem__c");

            migrationBuilder.AddColumn<decimal>(
                name: "Hours__c",
                table: "EfDemoWorkItem__c",
                type: "Number(6,1)",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Code__c",
                table: "EfDemoProject__c",
                type: "Text(40)",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "Text(80)",
                oldNullable: true);
        }
    }
}
