namespace GroupSplit.Seeder.Seeders.DTOs;

public class TransactionSeedDto
{
    public required Guid Id { get; init; }
    public required Guid PayerId { get; init; }
    /// <summary>
    /// What it was filed under, or null for a personal expense -- one the payer recorded
    /// for themselves, in their personal group and under no category. A category belongs
    /// to a group, so naming one is also what says which group the expense is in.
    /// </summary>
    public Guid? CategoryId { get; init; }
    public required decimal Amount { get; set; }
    public string? Currency { get; init; }

    /// <summary>
    /// The moment it was recorded, for the history: about two years of it, moved forward by
    /// whole months at seed time so it ends in the current month (see <c>SeededHistory</c>).
    /// Ignored when <see cref="DaysAgo"/> is set.
    /// </summary>
    public DateTimeOffset? DateTime { get; set; }

    /// <summary>
    /// Recorded this many days before the run instead, the way an imported row is dated.
    /// </summary>
    /// <remarks>
    /// For the handful of expenses that have to line up with a seeded bank row. Those rows
    /// are dated relative to the run so a database seeded months ago still reads as this
    /// week's, and an expense on a fixed date cannot be the same money as one of them for
    /// longer than a week -- which is the whole thing the pair exists to demonstrate.
    /// </remarks>
    public int? DaysAgo { get; init; }

    public required string Name { get; set; }
    public string? Description { get; set; }

    /// <summary>
    /// The shop this was spent at, by name, matching an entry in <c>merchants.json</c> --
    /// or null, which is most of them.
    /// </summary>
    /// <remarks>
    /// A real expense gets this by being filed from a bank row, and demo data has no bank
    /// behind its history, so it is named here instead. Named and not seeded per expense:
    /// the point of the table is that "Coffee run" in March and "Coffee run" in August are
    /// two expenses at one place, and a name in the seed file is how the file says that.
    /// </remarks>
    public string? Merchant { get; init; }

    /// <summary>
    /// The itemised bill behind it, or null -- which is nearly all of them.
    /// </summary>
    /// <remarks>
    /// Required in practice for an expense filed under a category whose rule is itemised:
    /// that division reads the bill and refuses by name when there is none, so a seed entry
    /// without one fails the run rather than quietly dividing some other way. Which is the
    /// behaviour worth having, and worth seeing once in the demo data.
    /// </remarks>
    public ReceiptSeedDto? Receipt { get; init; }

    /// <summary>
    /// A photo of the paper receipt, by file name under <c>SeedData/receipt-photos</c>, or
    /// null. Uploaded by <c>ReceiptPhotoSeeder</c> and attached to the expense.
    /// </summary>
    public string? Photo { get; init; }
}
