using GroupSplit.API.Errors;
using GroupSplit.API.Test.Base;
using GroupSplit.Shared;
using GroupSplit.Shared.Errors;
using Microsoft.Extensions.Time.Testing;

namespace GroupSplit.API.Test;

/// <summary>
/// The service-wide stop and daily cap on paid model calls (#461). The cap holding under
/// calls made at once is checked against Postgres in the integration tests.
/// </summary>
public class PaidOperationGateTest
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_daily_cap_lets_that_many_calls_through_and_starts_again_the_next_day()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 23, 0, 0, TimeSpan.Zero));
        var gate = PaidOperationGates.Over(new() { [PaidOperationNames.Decision] = 2 }, clock);

        Assert.True(await gate.TryTake(PaidOperationNames.Decision, Ct));
        Assert.True(await gate.TryTake(PaidOperationNames.Decision, Ct));
        Assert.False(await gate.TryTake(PaidOperationNames.Decision, Ct));

        var today = Assert.Single(await gate.List(Ct), operation => operation.Operation == PaidOperationNames.Decision);
        Assert.Equal(new PaidOperationResponse(PaidOperationNames.Decision, false, 2, 2), today);

        clock.Advance(TimeSpan.FromHours(1));

        Assert.True(await gate.TryTake(PaidOperationNames.Decision, Ct));
    }

    [Fact]
    public async Task A_stopped_operation_lets_nothing_through_until_it_is_resumed()
    {
        var gate = PaidOperationGates.Over();

        await gate.Set(PaidOperationNames.Decision, stopped: true, Guid.NewGuid(), Ct);

        Assert.False(await gate.TryTake(PaidOperationNames.Decision, Ct));
        Assert.True(await gate.TryTake(PaidOperationNames.ReceiptTranscription, Ct));
        Assert.True(Assert.Single(await gate.List(Ct), operation => operation.Operation == PaidOperationNames.Decision).Stopped);

        await gate.Set(PaidOperationNames.Decision, stopped: false, Guid.NewGuid(), Ct);

        Assert.True(await gate.TryTake(PaidOperationNames.Decision, Ct));
    }

    [Fact]
    public async Task An_operation_without_a_limit_lets_nothing_through()
    {
        var gate = PaidOperationGates.Over(new() { [PaidOperationNames.ReceiptTranscription] = 10 });

        Assert.False(await gate.TryTake(PaidOperationNames.Decision, Ct));
    }

    [Fact]
    public async Task Stopping_an_unknown_operation_is_not_found()
    {
        var refusal = await Assert.ThrowsAsync<NotFoundException>(() =>
            PaidOperationGates.Over().Set("everything", stopped: true, Guid.NewGuid(), Ct));

        Assert.Equal(ErrorCodes.PaidOperationNotFound, refusal.Code);
    }
}
