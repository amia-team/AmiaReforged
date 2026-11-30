using AmiaReforged.PwEngine.Database;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmiaReforged.PwEngine.Migrations;

[DbContext(typeof(PwEngineContext))]
[Migration("20261130220700_AddPlayerStallLeaseFundingAccount")]
public sealed class AddPlayerStallLeaseFundingAccount : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "lease_coinhouse_account_id",
            table: "player_stalls",
            type: "uuid",
            nullable: true);

        // Existing leases only recorded their current coinhouse link.
        migrationBuilder.Sql("""
            UPDATE player_stalls
            SET lease_coinhouse_account_id = coinhouse_account_id
            WHERE owner_character_id IS NOT NULL AND coinhouse_account_id IS NOT NULL;
            """);

        migrationBuilder.AlterColumn<long>(
            name: "Balance",
            table: "Vaults",
            type: "bigint",
            oldClrType: typeof(int),
            oldType: "integer");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<int>(
            name: "Balance",
            table: "Vaults",
            type: "integer",
            oldClrType: typeof(long),
            oldType: "bigint");

        migrationBuilder.DropColumn(
            name: "lease_coinhouse_account_id",
            table: "player_stalls");
    }
}
