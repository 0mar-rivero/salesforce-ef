using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Demo.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EfDemoTier__c",
                table: "Account",
                type: "Text(20)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EfDemoProject__c",
                columns: table => new
                {
                    Id = table.Column<string>(type: "Id", nullable: false),
                    Budget__c = table.Column<decimal>(type: "Number(16,2)", nullable: true),
                    Code__c = table.Column<string>(type: "Text(40)", nullable: true),
                    IsActive__c = table.Column<bool>(type: "Checkbox", nullable: false),
                    StartsOn__c = table.Column<DateOnly>(type: "Date", nullable: true),
                    Status__c = table.Column<string>(type: "Picklist", nullable: true)
                        .Annotation("Salesforce:PicklistValues", new[] { "Planned", "Running", "Done" })
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EfDemoProject__c", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "EfDemoWorkItem__c",
                columns: table => new
                {
                    Id = table.Column<string>(type: "Id", nullable: false),
                    Hours__c = table.Column<decimal>(type: "Number(6,1)", nullable: true),
                    Notes__c = table.Column<string>(type: "LongTextArea(2000)", nullable: true),
                    Project__c = table.Column<string>(type: "Lookup", nullable: true)
                        .Annotation("Salesforce:ReferenceTo", "EfDemoProject__c")
                        .Annotation("Salesforce:RelationshipName", "WorkItems")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EfDemoWorkItem__c", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EfDemoWorkItem__c_EfDemoProject__c_Project__c",
                        column: x => x.Project__c,
                        principalTable: "EfDemoProject__c",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EfDemoTier__c",
                table: "Account");

            migrationBuilder.DropTable(
                name: "EfDemoWorkItem__c");

            migrationBuilder.DropTable(
                name: "EfDemoProject__c");
        }
    }
}
