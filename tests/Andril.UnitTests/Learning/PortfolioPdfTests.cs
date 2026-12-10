using System.Text;
using Andril.Learning.Portfolio;
using Xunit;

namespace Andril.UnitTests.Learning;

public sealed class PortfolioPdfTests
{
    private static LearningPortfolio Portfolio(PortfolioTemplate template)
    {
        var portfolio = new LearningPortfolio(Guid.NewGuid(), Guid.NewGuid(), template);
        portfolio.AddProject(new(Guid.NewGuid(), "First — தமிழ்", "Description one"));
        portfolio.AddProject(new(Guid.NewGuid(), "Second — සිංහල", "Description two"));
        return portfolio;
    }

    [Theory]
    [InlineData(PortfolioTemplate.Developer)]
    [InlineData(PortfolioTemplate.Creative)]
    [InlineData(PortfolioTemplate.Professional)]
    public void AllApprovedTemplatesPreserveProjectOrderAndSupportedUnicode(PortfolioTemplate template)
    {
        var pdf = Encoding.Latin1.GetString(PortfolioPdfDocument.CreateOffline(Portfolio(template)).Bytes);
        Assert.StartsWith("%PDF-1.7", pdf);
        Assert.Contains(Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("Projects")), pdf);
        var first = Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("First"));
        var second = Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("Second"));
        Assert.Contains(first, pdf);
        Assert.Contains(second, pdf);
        Assert.True(pdf.IndexOf(first, StringComparison.Ordinal) < pdf.IndexOf(second, StringComparison.Ordinal));
        Assert.Contains("/FontFile2", pdf);
        Assert.DoesNotContain("/URI", pdf);
        Assert.DoesNotContain("/Annots", pdf);
    }

    [Fact]
    public void UnsupportedReferenceContentIsNotFetchedOrEmbedded()
    {
        var portfolio = new LearningPortfolio(Guid.NewGuid(), Guid.NewGuid(), PortfolioTemplate.Developer);
        portfolio.AddProject(new(Guid.NewGuid(), "Visible", "https://127.0.0.1:1/private"));
        var pdf = Encoding.Latin1.GetString(PortfolioPdfDocument.CreateOffline(portfolio).Bytes);
        Assert.Contains("Visible", pdf);
        Assert.DoesNotContain("127.0.0.1", pdf);
        Assert.DoesNotContain("/URI", pdf);
    }

    [Fact]
    public void CancellationNeverReturnsPartialOutput()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PortfolioPdfDocument.CreateOffline(Portfolio(PortfolioTemplate.Developer), cancelled.Token));
    }
}
