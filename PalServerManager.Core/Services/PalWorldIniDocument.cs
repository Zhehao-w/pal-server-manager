using System.Text;

namespace HaoHaoTianTian.PalHR.Services;

internal static class IniText
{
    public static byte[] Encode(string text, Encoding encoding) => [.. encoding.Preamble, .. encoding.GetBytes(text)];

    public static (string Text, Encoding Encoding) Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true));
        var text = reader.ReadToEnd();
        var encoding = reader.CurrentEncoding;
        if (!bytes.AsSpan().SequenceEqual(Encode(text, encoding)))
            throw new InvalidDataException("无法无损读取 INI，请检查文件编码。");
        return (text, encoding);
    }
}

public sealed class PalWorldIniDocument
{
    private Encoding _encoding = new UTF8Encoding(false);
    private readonly string _prefix;
    private readonly string _suffix;
    private readonly List<Entry> _entries;

    private PalWorldIniDocument(string prefix, string suffix, List<Entry> entries)
    {
        _prefix = prefix;
        _suffix = suffix;
        _entries = entries;
    }

    public static PalWorldIniDocument Parse(string content, bool requireWorldSection = false)
    {
        // A section-less fragment is also used when importing standalone settings.
        var inWorldSection = !requireWorldSection;
        var seenSection = false;
        var bodyStart = -1;
        for (var offset = 0; offset < content.Length;)
        {
            var next = content.IndexOf('\n', offset);
            if (next < 0) next = content.Length;
            var line = content.AsSpan(offset, next - offset).Trim();
            offset = next + 1;
            if (line.StartsWith("["))
            {
                if (!seenSection) bodyStart = -1;
                seenSection = true;
                inWorldSection = line.Equals("[/Script/Pal.PalGameWorldSettings]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var separator = line.IndexOf('=');
            if (!inWorldSection || separator < 0 ||
                !line[..separator].Trim().Equals("OptionSettings", StringComparison.OrdinalIgnoreCase)) continue;
            if (bodyStart >= 0) throw new InvalidOperationException("存在多个 OptionSettings，请先合并重复配置。");
            var value = line[(separator + 1)..].TrimStart();
            if (!value.StartsWith("(")) throw new InvalidOperationException("OptionSettings 缺少左括号。");
            bodyStart = content.AsSpan(0, next).TrimEnd().Length - value.Length + 1;
        }
        if (bodyStart < 0) throw new InvalidOperationException("未找到有效的 PalGameWorldSettings 区段或 OptionSettings。");
        var depth = 1;
        var quoted = false;
        var escaped = false;
        var end = -1;
        for (var index = bodyStart; index < content.Length; index++)
        {
            var character = content[index];
            if (escaped) { escaped = false; continue; }
            if (character == '\\' && quoted) { escaped = true; continue; }
            if (character == '"') { quoted = !quoted; continue; }
            if (quoted) continue;
            if (character == '(') depth++;
            else if (character == ')' && --depth == 0) { end = index; break; }
        }
        if (end < 0) throw new InvalidOperationException("PalWorldSettings.ini 的 OptionSettings 括号不完整。 ");
        var lineEnd = content.IndexOf('\n', end);
        var tail = content[(end + 1)..(lineEnd < 0 ? content.Length : lineEnd)].Trim();
        if (tail.Length > 0 && tail[0] is not (';' or '#')) throw new InvalidOperationException("OptionSettings 结尾无效。");
        return new PalWorldIniDocument(
            content[..bodyStart],
            content[end..],
            SplitEntries(content[bodyStart..end]));
    }

    public static async Task<PalWorldIniDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("找不到 Palworld 配置文件。", path);
        var (text, encoding) = IniText.Decode(await File.ReadAllBytesAsync(path, cancellationToken));
        var document = Parse(text);
        document._encoding = encoding;
        return document;
    }

    public bool TryGetValue(string key, out string value)
    {
        var entry = _entries.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        value = entry?.Value ?? "";
        return entry is not null;
    }

    public string GetRequiredValue(string key) =>
        TryGetValue(key, out var value) ? value : throw new InvalidOperationException($"配置中缺少设置 {key}。 ");

    public void SetValue(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains('=')) throw new ArgumentException("配置键无效。", nameof(key));
        WorldSettingsValueValidator.ValidateManagedValue(key, value);
        var entry = _entries.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        if (entry is null) _entries.Add(new Entry(key, value));
        else if (entry.Value != value) { entry.Value = value; entry.Original = null; }
    }

    public string Render() => _prefix + string.Join(',', _entries.Select(entry => entry.Original ?? $"{entry.Key}={entry.Value}")) + _suffix;

    public Task WriteAtomicAsync(string path, CancellationToken cancellationToken = default, Action? beforeCommit = null) =>
        new SafeFileService().WriteBytesAsync(path, IniText.Encode(Render(), _encoding),
            cancellationToken: cancellationToken, beforeCommit: beforeCommit);

    public static string Quote(string value) => $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    public static string Unquote(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\")
            : trimmed;
    }

    private static List<Entry> SplitEntries(string body)
    {
        var result = new List<Entry>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var start = 0;
        var hasEquals = false;
        var depth = 0;
        var quoted = false;
        var escaped = false;
        for (var index = 0; index <= body.Length; index++)
        {
            var atEnd = index == body.Length;
            var character = atEnd ? ',' : body[index];
            if (!atEnd)
            {
                if (escaped) { escaped = false; continue; }
                if (character == '\\' && quoted) { escaped = true; continue; }
                if (character == '"') { quoted = !quoted; continue; }
                if (!quoted)
                {
                    if (depth == 0 && character == '=')
                    {
                        if (hasEquals) throw new InvalidOperationException("设置项之间缺少逗号。");
                        hasEquals = true;
                    }
                    if (character == '(') depth++;
                    else if (character == ')') depth--;
                }
            }
            if (character != ',' || quoted || depth != 0) continue;
            hasEquals = false;
            var original = body[start..index];
            var raw = original.Trim();
            start = index + 1;
            if (raw.Length == 0) continue;
            var equals = raw.IndexOf('=');
            if (equals <= 0) throw new InvalidOperationException("无法解析 Palworld 设置项；请检查 OptionSettings 的逗号和引号。");
            var key = raw[..equals].Trim();
            if (!keys.Add(key))
                throw new InvalidOperationException("OptionSettings 中有重复的设置项，请先合并。");
            result.Add(new Entry(key, raw[(equals + 1)..].Trim()) { Original = original });
        }
        return result;
    }

    private sealed class Entry(string key, string value)
    {
        public string? Original { get; set; }
        public string Key { get; } = key;
        public string Value { get; set; } = value;
    }
}
