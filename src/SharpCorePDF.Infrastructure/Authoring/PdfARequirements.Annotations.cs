using SharpCorePDF.Domain.ValueObjects;
using SharpCorePDF.Infrastructure.Pdf;

namespace SharpCorePDF.Infrastructure.Authoring;

// The annotation check: the actions it carries, its appearance and that appearance's resources.
internal static partial class PdfARequirements
{
    /// <summary>Checks one annotation: its actions, its appearance and the resources of its appearance.</summary>
    /// <param name="reader">The source document.</param>
    /// <param name="value">The annotation, possibly as a reference.</param>
    /// <param name="where">The description of what carries the annotation, used in the report.</param>
    /// <param name="profile">The profile the document would be written for.</param>
    /// <param name="fonts">The fonts found so far, with whether each is embedded.</param>
    /// <param name="filterProblems">The list that receives the filters the profile forbids.</param>
    /// <param name="unsatisfied">The list that receives the requirements that are not met.</param>
    /// <param name="removable">The list that receives the features the writer removes.</param>
    /// <param name="repairable">The list that receives the entries the writer sets right.</param>
    /// <param name="visited">The objects already inspected.</param>
    private static void CheckAnnotation(
        PdfFileReader reader,
        PdfObject value,
        string where,
        PdfAProfile profile,
        Dictionary<string, bool> fonts,
        HashSet<string> filterProblems,
        List<string> unsatisfied,
        List<string> removable,
        List<string> repairable,
        HashSet<long> visited)
    {
        if (reader.ResolveDictionary(value) is not { } annotation)
        {
            return;
        }

        var subtype = annotation.GetName("Subtype") ?? "annotation";
        var description = $"the {subtype} of {where}";
        var profileName = PdfAProfileRules.Name(profile);

        if (annotation.GetName("Subtype") is { } type && !PdfAAnnotationRules.PermitsType(profile, type))
        {
            unsatisfied.Add($"{description} is of a type {profileName} does not permit.");
        }

        if (PdfAAnnotationRules.IsHidden(annotation, profile))
        {
            // Clearing a flag that hides the annotation would put on the page something nobody saw.
            unsatisfied.Add($"{description} is hidden by its flags, which {profileName} forbids; the writer does not change what a viewer shows.");
        }
        else if (PdfAAnnotationRules.NeedsPrintFlag(annotation, profile))
        {
            repairable.Add($"the flags of {description} did not set the Print bit {profileName} requires; the writer set it.");
        }

        if (PdfAAnnotationRules.IsWidget(annotation))
        {
            // A widget carries no action in an archival document: the form is read without running anything.
            if (annotation.ContainsKey("A") || annotation.ContainsKey("AA"))
            {
                removable.Add($"the action of {description}, which {profileName} does not let a widget carry");
            }
        }
        else
        {
            CheckAction(reader, annotation.Get("A"), description, profile, unsatisfied);
            CheckActionDictionary(reader, reader.ResolveDictionary(annotation.Get("AA")), description, profile, unsatisfied);
        }

        if (annotation.Get("AP") is null)
        {
            // What requires an appearance, and what exempts a descriptor from it, is the parts' difference here.
            // Parts 2 to 4 require one on every annotation that draws (6.3.3-1) with the clause's own
            // exceptions; part 1 requires one on a form field's widget (6.9-2) and on nothing else — its 6.5.3
            // asks what a stated appearance must look like, not that one is stated.
            var required = profile == PdfAProfile.PdfA1B
                ? PdfAAnnotationRules.IsWidget(annotation)
                : !PdfAAnnotationRules.IsExemptFromAppearance(reader, annotation, profile);

            if (required)
            {
                unsatisfied.Add($"{description} has no appearance stream, which {profileName} requires.");
            }

            return;
        }

        if (reader.ResolveDictionary(annotation.Get("AP")) is { } appearances)
        {
            // 6.3.3-2, and part 1's 6.5.3-4: the appearance dictionary holds the normal appearance only. A /D or
            // /R appearance is a second drawing of the annotation that the profile does not allow.
            foreach (var key in appearances.Entries
                .Select(entry => entry.Key)
                .Where(key => !string.Equals(key, "N", StringComparison.Ordinal)))
            {
                unsatisfied.Add(
                    $"the appearance dictionary of {description} holds an entry '{key}' other than /N, which {profileName} forbids.");
            }

            // 6.3.3-3, and part 1's 6.5.3-5: a button states one appearance per state, so its normal appearance
            // is a dictionary; a single stream leaves the states undefined.
            if (PdfAAnnotationRules.IsWidget(annotation)
                && string.Equals(annotation.GetName("FT"), "Btn", StringComparison.Ordinal)
                && reader.Resolve(appearances.Get("N")) is PdfStream)
            {
                unsatisfied.Add(
                    $"{description} is a button whose normal appearance is a single stream, where {profileName} requires one appearance per state.");
            }

            CheckStreams(
                reader,
                appearances.Get("N"),
                $"the appearance of {description}",
                profile,
                fonts,
                filterProblems,
                unsatisfied,
                visited);
        }
    }

}
