using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Xunit;

namespace Andril.UnitTests.Learning;

public sealed class LearningCataloguePublicationTests
{
    [Fact]
    public void SnapshotDefensivelyCopiesAndPreservesStableIdsAcrossRenameAndRetirement()
    {
        var category=Guid.NewGuid(); var skill=Guid.NewGuid();
        var categories=new[]{new LearningCatalogueCategory(category,"Synthetic test category")};
        var skills=new[]{new LearningCatalogueSkill(skill,category,"Synthetic skill",true,LearningSkillCatalogueStatus.Active)};
        var a=new LearningCataloguePublication(Guid.NewGuid(),"SYNTHETIC-ONLY",categories,skills);
        categories[0]=new(Guid.NewGuid(),"replacement"); skills[0]=skills[0] with {Approved=false};
        a.Eligibility().ValidateNewSelections([skill],[skill]);
        var b=new LearningCataloguePublication(Guid.NewGuid(),"SYNTHETIC-ONLY",a.Categories,[a.Skills[0] with {Name="Renamed",Status=LearningSkillCatalogueStatus.Retired}]);
        Assert.Equal(skill,b.Skills[0].Id); Assert.Equal("Synthetic skill",a.Skills[0].Name);
        Assert.Throws<ArgumentException>(()=>b.Eligibility().ValidateNewSelections([],[skill]));
    }
    [Fact]
    public void DuplicateIdsUnknownCategoryAndUnapprovedSelectionFailClosed()
    {
        var category=new LearningCatalogueCategory(Guid.NewGuid(),"Synthetic category");
        var skill=new LearningCatalogueSkill(Guid.NewGuid(),category.Id,"Synthetic",false,LearningSkillCatalogueStatus.Active);
        Assert.Throws<ArgumentException>(()=>new LearningCataloguePublication(Guid.NewGuid(),"TEST",[category,category],[skill]));
        Assert.Throws<ArgumentException>(()=>new LearningCataloguePublication(Guid.NewGuid(),"TEST",[category],[skill,skill]));
        Assert.Throws<ArgumentException>(()=>new LearningCataloguePublication(Guid.NewGuid(),"TEST",[],[skill]));
        var p=new LearningCataloguePublication(Guid.NewGuid(),"TEST",[category],[skill]);
        Assert.Throws<ArgumentException>(()=>p.Eligibility().ValidateNewSelections([skill.Id],[]));
        Assert.Throws<ArgumentException>(()=>p.Eligibility().ValidateNewSelections([Guid.NewGuid()],[]));
    }
}
