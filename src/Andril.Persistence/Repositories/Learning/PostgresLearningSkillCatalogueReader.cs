using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Skill = Andril.Learning.Entities.LearningSkillCatalogue.Skill;

namespace Andril.Persistence.Repositories.Learning;

/// <summary>
/// PostgreSQL implementation of <see cref="ILearningSkillCatalogueReader"/> querying
/// the versioned Learning skill catalogue table (DEC-M1-CAT-01).
/// </summary>
public sealed class PostgresLearningSkillCatalogueReader : ILearningSkillCatalogueReader
{
    private readonly DbContextOptions<LearningDbContext> _options;

    public PostgresLearningSkillCatalogueReader(DbContextOptions<LearningDbContext> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<LearningSkillCatalogueReadResult> ReadCurrentAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            await using var db = new LearningDbContext(_options);
            cancellationToken.ThrowIfCancellationRequested();

            var rows = await db.Database.SqlQuery<LearningSkillTaxonomyRow>($"""
                SELECT id AS "Id", category AS "Category", display_label AS "DisplayLabel",
                       version_hash AS "VersionHash", is_approved AS "IsApproved", status AS "Status"
                FROM andril_learning.learning_skill_catalogue
                WHERE is_approved = true
                """).ToArrayAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (rows.Length == 0)
            {
                return LearningSkillCatalogueReadResult.Unavailable();
            }

            var skills = new List<Skill>(rows.Length);
            foreach (var row in rows)
            {
                var status = Enum.TryParse<LearningSkillCatalogueStatus>(row.Status, true, out var parsedStatus)
                    ? parsedStatus
                    : LearningSkillCatalogueStatus.Active;

                skills.Add(new Skill(row.Id, row.IsApproved, status));
            }

            var catalogue = new LearningSkillCatalogue(skills);
            var revision = string.IsNullOrWhiteSpace(rows[0].VersionHash) ? "2026-11-29" : rows[0].VersionHash;

            return LearningSkillCatalogueReadResult.Available(catalogue, revision);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return LearningSkillCatalogueReadResult.Unavailable();
        }
    }
}

public sealed record LearningSkillTaxonomyRow
{
    public Guid Id { get; init; }
    public string Category { get; init; } = "";
    public string DisplayLabel { get; init; } = "";
    public string VersionHash { get; init; } = "";
    public bool IsApproved { get; init; }
    public string Status { get; init; } = "";
}
