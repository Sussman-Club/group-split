using GroupSplit.API.Services.Banking;

namespace GroupSplit.API.Test.Banking;

/// <summary>
/// A row filed with no name and no merchant is named after its description, which the
/// whole group then reads (#607).
/// </summary>
public class BankDescriptionsTest
{
    [Theory]
    [InlineData("POS DEBIT LIDL 4412 CARD 1234", "LIDL")]
    [InlineData("DEBIT CARD PURCHASE XXXX5521 TRATTORIA DA ENZO", "TRATTORIA DA ENZO")]
    [InlineData("CHECKCARD 0912 PUBLIX #1342", "PUBLIX")]
    [InlineData("TARGET 00027 12/13", "TARGET")]
    [InlineData("SQ *BLUE BOTTLE", "SQ *BLUE BOTTLE")]
    [InlineData("NETFLIX.COM", "NETFLIX.COM")]
    [InlineData("MC DONALDS", "MC DONALDS")]
    [InlineData("CREDIT KARMA", "CREDIT KARMA")]
    [InlineData("1234", "1234")]
    public void A_description_loses_card_digits_payment_words_and_references(string description, string expected) =>
        Assert.Equal(expected, BankDescriptions.Readable(description));
}
