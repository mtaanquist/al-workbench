using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ALDevToolbox.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeedExampleTestFile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The example test every generated test app starts with (#1889), for the
            // organisations that exist already; a new one gets it from
            // PlatformOrganizationFileSeeder. The body is copied here, not read from
            // PlatformOrganizationFiles, so this migration means the same thing forever.
            migrationBuilder.Sql("""
                INSERT INTO organization_files (organization_id, path, content, mustache_enabled, scope, ordering, updated_at)
                SELECT o.id, 'src/ExampleTest.Codeunit.al', $body$codeunit {{id_range_from}} "{{affix}}Example Test {{id_range_from}}"
                {
                    Subtype = Test;

                    var
                        Assert: Codeunit "Library Assert";
                        Any: Codeunit Any;

                    [Test]
                    procedure RandomValueIsInRange()
                    var
                        Value: Integer;
                    begin
                        // [GIVEN] A random value between 1 and 100
                        Value := Any.IntegerInRange(1, 100);

                        // [THEN] It is in that range
                        Assert.IsTrue((Value >= 1) and (Value <= 100), 'The value should be between 1 and 100.');
                    end;
                }$body$, true, 'EveryTestApp', 1, now()
                FROM organizations o
                WHERE NOT EXISTS (
                    SELECT 1 FROM organization_files f
                    WHERE f.organization_id = o.id AND f.path = 'src/ExampleTest.Codeunit.al');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM organization_files WHERE scope = 'EveryTestApp';");
        }
    }
}
