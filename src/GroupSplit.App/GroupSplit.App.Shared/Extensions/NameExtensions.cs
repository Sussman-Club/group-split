using GroupSplit.Shared;

namespace GroupSplit.App.Shared.Extensions;

public static class NameExtensions
{
    /// <summary>
    /// What to call somebody in a list of a group's people, saying so when they are a guest,
    /// a guest who was removed, or somebody who left.
    /// </summary>
    /// <remarks>
    /// One helper rather than a marker per screen, because the marker has to be everywhere
    /// a person can be chosen -- who paid, whose share, who a rule names -- and a screen
    /// that forgot it would be offering a guest as though they were a member. The name
    /// itself falls back to the address, which is all a group knows about somebody who has
    /// never signed in; see <see cref="UserInfo.FullName"/>.
    /// <para>
    /// Past before guest. A removed guest carries both flags -- the API goes on saying what
    /// they were -- and read the other way round they would be labelled as a guest still in
    /// the group, which is exactly what removing them stopped them being.
    /// </para>
    /// </remarks>
    public static string Label(this UserInfo? person) =>
        person switch
        {
            null => string.Empty,
            { IsPastMember: true, IsGuest: true } => ParticipantCopy.RemovedGuest(person.FullName),
            { IsPastMember: true } => ParticipantCopy.Left(person.FullName),
            { IsGuest: true } => ParticipantCopy.Guest(person.FullName),
            _ => person.FullName
        };

    /// <summary>
    /// A list of names as a sentence says it: "Groceries, Utilities and Rent".
    /// </summary>
    /// <param name="conjunction">
    /// "and" for things that are all true together -- the categories that divide by one rule
    /// -- or "or" where the reader picks one out, as in the rules an unfitted expense might
    /// belong to.
    /// </param>
    public static string Listed(this IReadOnlyList<string> names, string conjunction = "and") =>
        names.Count < 2
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(names.Count - 1))} {GroupSplit.App.Shared.Localization.UiText.Get(conjunction)} {names[^1]}";

    /// <summary>Up to two initials from a display name, e.g. "Anabel Benítez" → "AB".</summary>
    public static string Initials(this string? name) =>
        string.Concat(
            (name ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Take(2)
                .Select(part => char.ToUpperInvariant(part[0])));

    /// <summary>
    /// Two letters for a category's tile: the first of each of two words ("Lift passes" →
    /// "LP"), or the first two of a single word ("Groceries" → "Gr").
    /// </summary>
    /// <remarks>
    /// Not <see cref="Initials"/>, which gives a one-word name one letter: most categories
    /// are one word, and "Groceries" and "Gas" would both be "G". Counted in text elements
    /// rather than chars, so an emoji or an accent typed as two code points stays whole.
    /// </remarks>
    public static string CategoryInitials(this string? name)
    {
        var words = (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return string.Empty;
        }

        if (words.Length > 1)
        {
            return FirstElement(words[0]).ToUpperInvariant() + FirstElement(words[1]).ToUpperInvariant();
        }

        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(words[0]);
        var first = elements.MoveNext() ? (string)elements.Current : string.Empty;
        var second = elements.MoveNext() ? (string)elements.Current : string.Empty;
        return first.ToUpperInvariant() + second.ToLowerInvariant();
    }

    private static string FirstElement(string word) =>
        System.Globalization.StringInfo.GetNextTextElement(word);

    /// <summary>
    /// A stable avatar tint for a name, so the same person always gets the
    /// same colour across the app without storing anything.
    /// </summary>
    public static string AvatarTone(this string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "";
        }

        var hash = 0;
        foreach (var c in name)
        {
            hash = (hash * 31 + c) & 0x7fffffff;
        }

        return (hash % 3) switch
        {
            1 => "clay",
            2 => "ink",
            _ => ""
        };
    }
}
