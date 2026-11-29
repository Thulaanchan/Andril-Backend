using System;
using System.Collections.Generic;
using System.Linq;

namespace Andril.Economy.Wallet;

/// <summary>
/// Immutable representation of an approved commercial coin package tier (DEC-M2-FIN-01).
/// </summary>
public sealed record CoinPackageTier(
    string Id,
    string DisplayName,
    long Coins,
    int UsdMinorUnits,
    int BonusPercent);

/// <summary>
/// Authoritative catalogue of commercial coin packages ratified under AND-M5-MASTER-DECISIONS-20261129-01.
/// </summary>
public static class CoinPackageCatalogue
{
    public const string Version = "2026-11-29";

    public static IReadOnlyList<CoinPackageTier> Packages { get; } = Array.AsReadOnly(new[]
    {
        new CoinPackageTier("coins-100", "100 Coins", 100, 99, 0),
        new CoinPackageTier("coins-550", "550 Coins (+10% Bonus)", 550, 499, 10),
        new CoinPackageTier("coins-1200", "1,200 Coins (+20% Bonus)", 1200, 999, 20),
        new CoinPackageTier("coins-2500", "2,500 Coins (+25% Bonus)", 2500, 1999, 25)
    });

    public static CoinPackageTier Find(string id) =>
        Packages.SingleOrDefault(p => p.Id == id)
        ?? throw new ArgumentException("Unsupported coin package tier.", nameof(id));
}
