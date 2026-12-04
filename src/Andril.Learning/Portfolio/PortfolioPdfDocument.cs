using Andril.Learning.CV;

namespace Andril.Learning.Portfolio;

/// <summary>Private Portfolio PDF projection. It deliberately reuses the approved CV
/// projection and pinned-font renderers: only supported, structured project text is emitted;
/// media and external references remain inert and are never fetched or embedded.</summary>
public sealed class PortfolioPdfDocument
{
    private readonly byte[] content;
    private PortfolioPdfDocument(byte[] content) => this.content = content;
    public byte[] Bytes => (byte[])content.Clone();

    public static PortfolioPdfDocument CreateOffline(LearningPortfolio portfolio, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(portfolio);
        cancellationToken.ThrowIfCancellationRequested();
        var cv = new LearningCv(Guid.NewGuid(), portfolio.OwnerLearningProfileId, ToCvTemplate(portfolio.Template));
        var section = cv.GetSection(CvSectionCategory.Projects);
        var entries = new List<CvSection.Entry>();
        foreach (var project in portfolio.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            AddSupported(fields, "ProjectTitle", project.Title);
            AddSupported(fields, "Description", project.Description);
            if (fields.Count == 0) continue;
            entries.Add(CvStructuredFields.ReviewedEntry(Guid.NewGuid(), section.Id, section.Category, fields));
        }
        cv.EditSection(section.Id, section.Category, entries);
        cancellationToken.ThrowIfCancellationRequested();
        return new(CvPdfDocument.CreateOffline(cv, cancellationToken).Bytes);
    }

    private static void AddSupported(IDictionary<string, string> fields, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            // Validate through the same allowlist/prohibited-content rules as CV export.
            CvStructuredFields.ReviewedEntry(Guid.NewGuid(), Guid.NewGuid(), CvSectionCategory.Projects,
                new Dictionary<string, string> { [key] = value });
            fields[key] = value;
        }
        catch (ArgumentException)
        {
            // Unsupported project text is withheld; it is never fetched, transformed or
            // silently included in PDF metadata/annotations.
        }
    }

    private static CvTemplate ToCvTemplate(PortfolioTemplate template) => template switch
    {
        PortfolioTemplate.Developer => CvTemplate.Modern,
        PortfolioTemplate.Creative => CvTemplate.Creative,
        PortfolioTemplate.Professional => CvTemplate.Professional,
        _ => throw new ArgumentException("Unsupported Portfolio template.", nameof(template))
    };
}
