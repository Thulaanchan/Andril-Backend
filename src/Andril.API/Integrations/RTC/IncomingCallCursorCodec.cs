using System.Security.Cryptography;
using System.Text.Json;
using Andril.Communication.Interfaces;
using Andril.Persistence.Repositories.Communication;
using Microsoft.AspNetCore.DataProtection;

namespace Andril.API.Integrations.RTC;

/// <summary>Authenticated opaque selector bound to the current private module identity.</summary>
public sealed class IncomingCallCursorCodec(IDataProtectionProvider provider)
{
    private IDataProtector Protector(Guid subject, ChatModule module, Guid profile) =>
        provider.CreateProtector("Andril.IncomingCalls.v1", subject.ToString("D"),
            ((int)module).ToString(System.Globalization.CultureInfo.InvariantCulture), profile.ToString("D"));

    public string Encode(Guid subject, ChatModule module, Guid profile, IncomingCallPosition position) =>
        Protector(subject, module, profile).Protect(JsonSerializer.Serialize(position));

    public bool TryDecode(string? value, Guid subject, ChatModule module, Guid profile,
        out IncomingCallPosition? position)
    {
        position = null;
        if (value is null) return true;
        if (value.Length is 0 or > 2048) return false;
        try
        {
            position = JsonSerializer.Deserialize<IncomingCallPosition>(Protector(subject, module, profile).Unprotect(value));
            return position is not null && position.CallId != Guid.Empty
                && position.CreatedAtUtc != default && position.CreatedAtUtc.Offset == TimeSpan.Zero;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return false;
        }
    }
}
