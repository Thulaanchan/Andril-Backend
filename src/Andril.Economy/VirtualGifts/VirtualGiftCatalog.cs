namespace Andril.Economy.VirtualGifts;

public interface IVirtualGiftCatalog
{
    IReadOnlyList<VirtualGift> GetAllActiveGifts();
    VirtualGift? FindGift(string giftId);
    bool IsValidGift(string giftId);
}

public sealed class ConfiguredVirtualGiftCatalog : IVirtualGiftCatalog
{
    private readonly IReadOnlyDictionary<string, VirtualGift> catalog;

    /// <summary>
    /// Production registrations are intentionally empty until an attributable, approved
    /// product catalogue is supplied. Legacy source constants are not product approval.
    /// </summary>
    public ConfiguredVirtualGiftCatalog() : this(Array.Empty<VirtualGift>()) { }

    /// <summary>Creates a catalog from an explicitly supplied approved product set.</summary>
    public ConfiguredVirtualGiftCatalog(IEnumerable<VirtualGift> gifts)
    {
        ArgumentNullException.ThrowIfNull(gifts);
        var entries = new Dictionary<string, VirtualGift>(StringComparer.OrdinalIgnoreCase);
        foreach (var gift in gifts)
        {
            if (gift is null || string.IsNullOrWhiteSpace(gift.GiftId)
                || string.IsNullOrWhiteSpace(gift.Name) || string.IsNullOrWhiteSpace(gift.Category)
                || gift.CoinCost <= 0
                || !entries.TryAdd(gift.GiftId, gift))
                throw new ArgumentException("Gift catalog entries must be valid and unique.", nameof(gifts));
        }
        catalog = entries;
    }

    public IReadOnlyList<VirtualGift> GetAllActiveGifts() =>
        catalog.Values.Where(gift => gift.IsActive).ToList();

    public VirtualGift? FindGift(string giftId) =>
        !string.IsNullOrWhiteSpace(giftId) && catalog.TryGetValue(giftId, out var gift) && gift.IsActive ? gift : null;

    public bool IsValidGift(string giftId) =>
        FindGift(giftId) is not null;
}
