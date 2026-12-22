using GroupSplit.Shared;
using Microsoft.AspNetCore.Components;

namespace GroupSplit.App.Shared.Services;

/// <summary>
/// The home page's reads, carried from the prerender into the live page (#593).
/// </summary>
/// <remarks>
/// Without this the home page either read everything twice, once for markup that was thrown
/// away, or showed its skeleton until the live page had read it. Only a complete set is
/// carried, and the live page takes it once: a later visit to the home page reads afresh.
/// </remarks>
public class DashboardTracker
{
    [PersistentState]
    public DashboardSnapshot? Snapshot { get; set; }
}

public sealed record DashboardSnapshot(
    UserPositionResponse Position,
    List<GroupResponse> Groups,
    PagedResponse<UserActivityResponse> Activity,
    ExpenseShareSummaryResponse ThisMonth,
    ExpenseShareSummaryResponse LastMonth);

/// <summary>
/// The inbox badge's two counts, carried from the prerender into the live page (#593), so
/// the number is in the first markup and the live page does not ask for it again.
/// </summary>
public class InboxCountsTracker
{
    [PersistentState]
    public int? Receipts { get; set; }

    [PersistentState]
    public int? Bank { get; set; }
}
