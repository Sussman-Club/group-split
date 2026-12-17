using System.Collections;
using System.ComponentModel.DataAnnotations;

namespace GroupSplit.API.Extensions;

/// <summary>
/// Validation for a model produced by applying a JSON Patch.
/// </summary>
/// <remarks>
/// <c>AddValidation()</c> validates an endpoint's parameters. On the PATCH routes the
/// parameter is the <c>JsonPatchDocument</c>, not the model applying it produces, so the
/// model reached the service having been checked by nothing: every annotation the create
/// path enforces — required names, string lengths, the two-decimal limit on an amount —
/// was skipped on update. A name could be cleared, a description could be any length, and
/// an amount could carry fractions of a cent that the split arithmetic then divided up.
/// <para>
/// <c>Validator</c> checks a model's own properties and does not look inside its lists,
/// which <c>AddValidation()</c> does. The elements are checked here as well, or a share of
/// 33.333 passed on update that create refused (#594).
/// </para>
/// </remarks>
public static class PatchedModel
{
    /// <summary>
    /// Validates <paramref name="model"/>, handing back the response to return when it
    /// does not hold up.
    /// </summary>
    public static bool IsValid<T>(T model, out IResult problem) where T : notnull
    {
        var failures = new List<(string Member, string Error)>();

        Collect(model, prefix: "", failures);

        foreach (var property in model.GetType().GetProperties())
        {
            if (property.GetIndexParameters().Length > 0
                || property.PropertyType == typeof(string)
                || property.GetValue(model) is not IEnumerable elements)
            {
                continue;
            }

            var index = 0;
            foreach (var element in elements)
            {
                if (element is not null && !element.GetType().IsValueType && element is not string)
                {
                    Collect(element, $"{property.Name}[{index}].", failures);
                }

                index++;
            }
        }

        if (failures.Count == 0)
        {
            problem = Results.Empty;
            return true;
        }

        // Shaped the way the framework reports validation failures on the create routes,
        // so a client sees one format whichever verb it used.
        problem = Results.ValidationProblem(failures
            .GroupBy(failure => failure.Member, failure => failure.Error)
            .ToDictionary(group => group.Key, group => group.ToArray()));

        return false;
    }

    private static void Collect(object model, string prefix, List<(string Member, string Error)> failures)
    {
        var results = new List<ValidationResult>();

        Validator.TryValidateObject(model, new ValidationContext(model), results, validateAllProperties: true);

        failures.AddRange(results.SelectMany(result => result.MemberNames
            .DefaultIfEmpty(string.Empty)
            .Select(member => (prefix + member, result.ErrorMessage ?? "Invalid value."))));
    }
}
