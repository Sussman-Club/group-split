using GroupSplit.Data;
using GroupSplit.Data.Entities;
using GroupSplit.Data.Extensions;
using GroupSplit.Seeder.Abstractions;
using GroupSplit.Seeder.Seeders.Base;
using GroupSplit.Seeder.Seeders.DTOs;
using GroupSplit.Shared;
using Microsoft.EntityFrameworkCore;

namespace GroupSplit.Seeder.Seeders;

/// <summary>
/// Repayments between seeded members.
/// </summary>
/// <remarks>
/// Without these the demo data is all one direction: every balance only ever grows, the
/// Settle page's history is empty, and a group's ledger filtered to settlements shows
/// nothing at all. A group that has been running for a year and never squared up once is
/// not a profile anybody recognises.
/// <para>
/// It runs after the expenses so the dates interleave the way they would have happened,
/// and it writes through <see cref="TransferExtensions.SettlementBetween"/> rather than
/// constructing a row --
/// the factory is what guarantees the single split to the recipient that makes both
/// balances move.
/// </para>
/// </remarks>
[DependsOn(typeof(TransactionSeeder))]
[DependsOn(typeof(UserSeeder))]
public class SettlementSeeder(
    AppDbContext db,
    TimeProvider clock,
    ILogger<SettlementSeeder> logger,
    ISeedDataSource<SettlementSeedDto> source)
    : AppDbContextSeeder<Transfer, SettlementSeedDto>(db, source, logger)
{
    protected override async Task<Transfer?> MapAsync(SettlementSeedDto dto,
        CancellationToken ct = default)
    {
        // Moved with the expenses, so the repayments stay where they were among them.
        if (dto.FromUserId == dto.ToUserId || SeededHistory.Move(dto.DateTime, clock.GetUtcNow()) is not { } when)
        {
            return null;
        }

        var group = await DbContext.Set<Group>().FindAsync([dto.GroupId], ct);
        var from = await DbContext.Set<User>().FindAsync([dto.FromUserId], ct);
        var to = await DbContext.Set<User>().FindAsync([dto.ToUserId], ct);

        if (group is null || from is null || to is null)
        {
            return null;
        }

        return group.SettlementBetween(from, to, dto.Amount, when, from, TransactionSource.Manual,
            dto.Description);
    }

    /// <summary>
    /// Matched on what identifies a repayment rather than on an id, because the factory
    /// that builds one does not take an id -- see <see cref="SettlementSeedDto"/>. Not on
    /// the date: that moves with the month the seeder runs in, so a second run a month
    /// later would not find the first. No two seeded repayments share a group, a payer and
    /// an amount, which is what makes this enough to re-run the seeder safely.
    /// </summary>
    protected override Task<bool> ExistsAsync(Transfer entity, CancellationToken ct) =>
        DbContext.Set<Transfer>().AnyAsync(existing =>
            existing.GroupId == entity.GroupId &&
            existing.UserId == entity.UserId &&
            existing.Amount == entity.Amount, ct);
}
