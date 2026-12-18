namespace GroupSplit.Seeder.Options;

public sealed class SeederPaths
{
    public required string Groups { get; init; }
    public required string Users { get; init; }
    public required string Categories { get; init; }
    public required string Transactions { get; init; }
    public required string Settlements { get; init; }
    public required string BankConnections { get; init; }
    public required string Merchants { get; init; }
    public required string Guests { get; init; }
    public required string Receipts { get; init; }

    /// <summary>The folder the receipt photos named in the seed files are in.</summary>
    public required string ReceiptPhotos { get; init; }
}
