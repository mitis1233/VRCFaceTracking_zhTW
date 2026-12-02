using System.Buffers.Binary;

namespace VRCFaceTracking.Core.OSC;

/// <summary>
/// 直輸模式用的封包過濾器。
/// 全程直接操作原始位元組：被保留的訊息完全不重新編碼，內容與原封包逐位元組相同。
/// 只有「同一個 bundle 裡一部分要轉發、一部分不要」時，才會重新組一個新的 bundle
/// （bundle 標頭與 timetag 會原樣保留）。
/// </summary>
public static class OscPassthroughFilter
{
    private const int BundleHeaderLength = 16; // "#bundle\0" (8) + timetag (8)
    private const int MaxBundleDepth = 8;
    private const string AvatarParameterPrefix = "/avatar/parameters/";

    // ───────────────────────── 分類 ─────────────────────────

    /// <summary>
    /// 判斷一個 OSC 位址是不是「眼追」資料；不是的一律視為「臉追」。
    /// 眼追：/tracking/eye/*，或參數名稱包含 eye / pupil / gaze / blink（eyebrow 除外，那是臉）。
    /// 臉追：/tracking/face/*（二進位臉追資料）以及其餘所有位址。
    /// </summary>
    public static bool IsEyeAddress(ReadOnlySpan<char> address)
    {
        if (address.IsEmpty)
        {
            return false;
        }

        if (address.StartsWith("/tracking/eye", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (address.StartsWith("/tracking/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = address.StartsWith(AvatarParameterPrefix, StringComparison.OrdinalIgnoreCase)
            ? address[AvatarParameterPrefix.Length..]
            : address;

        if (name.IndexOf("pupil", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("gaze", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("blink", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        // "eye" 但要排除 "eyebrow"
        var start = 0;
        while (start < name.Length)
        {
            var idx = name[start..].IndexOf("eye", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            var after = start + idx + 3;
            if (!name[after..].StartsWith("brow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            start = after;
        }

        return false;
    }

    public static bool IsEyeAddress(string? address) => address != null && IsEyeAddress(address.AsSpan());

    private static bool IsEyeAddress(ReadOnlySpan<byte> address)
    {
        // OSC 位址只會是 ASCII，直接逐位元組展開成 char 即可
        if (address.Length <= 256)
        {
            Span<char> buffer = stackalloc char[address.Length];
            for (var i = 0; i < address.Length; i++)
            {
                buffer[i] = (char)address[i];
            }

            return IsEyeAddress(buffer);
        }

        return IsEyeAddress(System.Text.Encoding.ASCII.GetString(address));
    }

    // ───────────────────────── 偵測 ─────────────────────────

    /// <summary>
    /// 偵測一個封包（單一訊息或 bundle）裡有沒有眼追 / 臉追資料，用來判斷「目前是否真的有資料輸入」。
    /// </summary>
    public static void Detect(ReadOnlySpan<byte> packet, out bool hasEye, out bool hasFace)
    {
        hasEye = false;
        hasFace = false;
        DetectInto(packet, ref hasEye, ref hasFace, 0);
    }

    private static void DetectInto(ReadOnlySpan<byte> span, ref bool hasEye, ref bool hasFace, int depth)
    {
        if (span.IsEmpty || (hasEye && hasFace))
        {
            return;
        }

        if (IsBundle(span))
        {
            if (span.Length < BundleHeaderLength || depth >= MaxBundleDepth)
            {
                return;
            }

            var offset = BundleHeaderLength;
            while (offset + 4 <= span.Length)
            {
                var size = BinaryPrimitives.ReadInt32BigEndian(span.Slice(offset, 4));
                offset += 4;

                if (size <= 0 || size > span.Length - offset)
                {
                    break;
                }

                DetectInto(span.Slice(offset, size), ref hasEye, ref hasFace, depth + 1);
                offset += size;
            }

            return;
        }

        if (span[0] != (byte)'/')
        {
            return;
        }

        var end = span.IndexOf((byte)0);
        var addressBytes = end < 0 ? span : span[..end];
        if (IsEyeAddress(addressBytes))
        {
            hasEye = true;
        }
        else
        {
            hasFace = true;
        }
    }

    // ───────────────────────── 過濾 ─────────────────────────

    /// <summary>
    /// 依臉追 / 眼追開關過濾一個 UDP 封包（單一訊息或 bundle）。
    /// </summary>
    /// <returns>
    /// 要轉發的位元組。內容完全沒變時回傳原本的 <paramref name="packet"/>（不複製）；
    /// 全部被濾掉時回傳空（IsEmpty = true）。
    /// </returns>
    public static ReadOnlyMemory<byte> Filter(ReadOnlyMemory<byte> packet, bool allowEye, bool allowFace)
    {
        if (allowEye && allowFace)
        {
            return packet; // 兩者都轉發 = 完整複製，連解析都省了
        }

        if (!allowEye && !allowFace)
        {
            return default;
        }

        return FilterElement(packet, allowEye, allowFace, 0);
    }

    private static ReadOnlyMemory<byte> FilterElement(ReadOnlyMemory<byte> element, bool allowEye, bool allowFace, int depth)
    {
        var span = element.Span;
        if (span.IsEmpty)
        {
            return default;
        }

        if (IsBundle(span))
        {
            return FilterBundle(element, allowEye, allowFace, depth);
        }

        if (span[0] != (byte)'/')
        {
            return default; // 不是 OSC 訊息，無法分類
        }

        var end = span.IndexOf((byte)0);
        var addressBytes = end < 0 ? span : span[..end];
        var isEye = IsEyeAddress(addressBytes);
        return (isEye ? allowEye : allowFace) ? element : default;
    }

    private static ReadOnlyMemory<byte> FilterBundle(ReadOnlyMemory<byte> bundle, bool allowEye, bool allowFace, int depth)
    {
        var span = bundle.Span;
        if (span.Length < BundleHeaderLength || depth >= MaxBundleDepth)
        {
            return default;
        }

        var kept = new List<ReadOnlyMemory<byte>>();
        var changed = false;
        var offset = BundleHeaderLength;

        while (offset + 4 <= span.Length)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(span.Slice(offset, 4));
            offset += 4;

            if (size <= 0 || size > span.Length - offset)
            {
                changed = true; // 結構損毀，剩下的不要了
                break;
            }

            var element = bundle.Slice(offset, size);
            offset += size;

            var filtered = FilterElement(element, allowEye, allowFace, depth + 1);
            if (filtered.IsEmpty)
            {
                changed = true;
                continue;
            }

            if (filtered.Length != element.Length)
            {
                changed = true;
            }

            kept.Add(filtered);
        }

        if (!changed)
        {
            return bundle;
        }

        if (kept.Count == 0)
        {
            return default;
        }

        var totalLength = BundleHeaderLength;
        foreach (var item in kept)
        {
            totalLength += 4 + item.Length;
        }

        var result = new byte[totalLength];
        span[..BundleHeaderLength].CopyTo(result);

        var write = BundleHeaderLength;
        foreach (var item in kept)
        {
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(write, 4), item.Length);
            write += 4;
            item.Span.CopyTo(result.AsSpan(write));
            write += item.Length;
        }

        return result;
    }

    private static bool IsBundle(ReadOnlySpan<byte> span) =>
        span.Length >= 8 && span[..8].SequenceEqual("#bundle\0"u8);
}
