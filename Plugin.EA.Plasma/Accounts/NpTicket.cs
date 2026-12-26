using System.Buffers.Binary;
using System.Text;

namespace Plugin.EA.Plasma.Accounts;

/// <summary>
/// The parts of a PSN (or RPCN) NP ticket that say who the player is: 4 bytes of version, a u32 length, then typed
/// items (u16 type, u16 length, content). Item 0x3000 is the body, with in order: serial, issuer id, two dates, user
/// id (u64), online id (string), ... The signature is not checked, since nobody here holds Sony's (or RPCN's) key: a
/// ticket tells names apart, it does not prove them.
/// </summary>
public sealed record NpTicket(ulong UserId, string OnlineId)
{
    private const ushort U64 = 0x0002, Text = 0x0004, Body = 0x3000;

    /// <summary>Null when it is not a ticket. Anything may follow it.</summary>
    public static NpTicket? Parse(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8)
            return null;
        ReadOnlySpan<byte> items = raw[8..];
        while (Next(ref items, out ushort type, out ReadOnlySpan<byte> content))
        {
            if (type != Body)
                continue;
            ulong? user = null;
            while (Next(ref content, out type, out ReadOnlySpan<byte> field))
            {
                if (type == U64 && field.Length == 8 && user is null)
                    user = BinaryPrimitives.ReadUInt64BigEndian(field);
                else if (type == Text && user is { } id)
                    return Encoding.ASCII.GetString(field).TrimEnd('\0') is var name && IsOnlineId(name) ? new(id, name) : null;
            }
            return null;
        }
        return null;
    }

    /// <summary>What PSN and RPCN let someone call themselves.</summary>
    public static bool IsOnlineId(string name) => name.Length is > 0 and <= 16 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Next(ref ReadOnlySpan<byte> items, out ushort type, out ReadOnlySpan<byte> content)
    {
        type = 0;
        content = default;
        if (items.Length < 4)
            return false;
        type = BinaryPrimitives.ReadUInt16BigEndian(items);
        int length = BinaryPrimitives.ReadUInt16BigEndian(items[2..]);
        if (items.Length < 4 + length)
            return false;
        content = items.Slice(4, length);
        items = items[(4 + length)..];
        return true;
    }
}
