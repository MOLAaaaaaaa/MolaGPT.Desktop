using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MolaGPT.Presentation.Visuals;

/// <summary>
/// What <see cref="MolaUiReader"/> made of a fence. Values are plain objects:
/// Dictionary&lt;string, object?&gt;, List&lt;object?&gt;, string, double, bool, null.
/// </summary>
/// <param name="Done">False when the text stops midway; what was written so far is still in <paramref name="Value"/>.</param>
/// <param name="Partial">Objects and lists whose closing bracket has not arrived.</param>
public sealed record MolaUiDocument(object? Value, bool Done, IReadOnlySet<object> Partial, string? Error);

/// <summary>
/// Reads the JSON a model writes, whole or half-streamed.
///
/// Tolerates what models actually get wrong, all of it seen in real answers:
/// trailing commas, comments, unescaped quotes and newlines in strings, LaTeX
/// backslashes that were not doubled, miscounted closing brackets, and
/// expressions left unquoted where a number belongs ([x, -2 * f]).
///
/// Same rules as the web client's js/mola-ui-core.js; the shared cases are in
/// tests/MolaGPT.MolaUi/cases.json.
/// </summary>
public static partial class MolaUiReader
{
    private const int MaxDepth = 32;

    /// <summary>Greek variable names stay readable to whoever scans the text.</summary>
    private static readonly JsonWriterOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="final">No more text is coming.</param>
    public static MolaUiDocument Read(string source, bool final)
    {
        var reader = new Reader(source, final);
        try
        {
            var value = reader.ReadAll();
            return new MolaUiDocument(value, !reader.Cut, reader.Partial, null);
        }
        catch (FormatException ex)
        {
            return new MolaUiDocument(null, true, reader.Partial, ex.Message);
        }
    }

    /// <summary>As a <see cref="JsonElement"/>, for the component specs. Numbers
    /// JSON cannot carry (NaN, infinity) become null: missing, not zero.</summary>
    public static JsonElement ToJson(object? value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Unescaped)) Write(writer, value);
        return JsonDocument.Parse(stream.ToArray()).RootElement;
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case string s: writer.WriteStringValue(s); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case double d when double.IsFinite(d): writer.WriteNumberValue(d); break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list) Write(writer, item);
                writer.WriteEndArray();
                break;
            case Dictionary<string, object?> map:
                writer.WriteStartObject();
                foreach (var (key, item) in map)
                {
                    writer.WritePropertyName(key);
                    Write(writer, item);
                }

                writer.WriteEndObject();
                break;
            default: writer.WriteNullValue(); break;
        }
    }

    [GeneratedRegex(@"^[-+]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][-+]?[0-9]+)?$")]
    private static partial Regex NumberPattern();

    /// <summary>What follows a number when it is really the start of a formula.</summary>
    [GeneratedRegex(@"^\s*[-+*/^]\s*[A-Za-z0-9_(.]")]
    private static partial Regex ArithmeticAhead();

    [GeneratedRegex(@"^[\]}\s]*,\s*\{")]
    private static partial Regex StrayComponent();

    [GeneratedRegex(@"^[\]},;\s]+$")]
    private static partial Regex OnlyClosers();

    private sealed class Reader
    {
        /// <summary>"Nothing was read", as opposed to a null that was written.</summary>
        private static readonly object Nothing = new();

        private readonly string _text;
        /// <summary>The answer is over and stops on a closing bracket: only the
        /// remaining closers are missing.</summary>
        private readonly bool _closed;
        private int _i;

        public bool Cut { get; private set; }
        public HashSet<object> Partial { get; } = new(ReferenceEqualityComparer.Instance);

        public Reader(string text, bool final)
        {
            _text = text;
            var tail = text.AsSpan().TrimEnd();
            _closed = final && tail.Length > 0 && (tail[^1] is '}' or ']');
        }

        public object? ReadAll()
        {
            var value = Value(0);
            // A bracket closed too early leaves the components after it at the
            // top level: they still belong to children.
            while (!Cut && value is Dictionary<string, object?> root
                   && root.GetValueOrDefault("children") is List<object?> children
                   && StrayComponent().IsMatch(Slice(_i, 80)))
            {
                _i = _text.IndexOf('{', _i);
                var item = Value(1);
                if (!ReferenceEquals(item, Nothing)) children.Add(item);
            }

            if (!Cut && Skip() && !OnlyClosers().IsMatch(_text[_i..])) throw new FormatException("JSON 后面还有多余内容");
            return ReferenceEquals(value, Nothing) ? null : value;
        }

        private string Slice(int start, int length) =>
            start >= _text.Length ? string.Empty : _text.Substring(start, Math.Min(length, _text.Length - start));

        private char At(int index) => index < _text.Length ? _text[index] : '\0';

        private bool Skip()
        {
            while (_i < _text.Length)
            {
                var c = _text[_i];
                if (c is ' ' or '\n' or '\r' or '\t' or '\ufeff' or '\u00a0') { _i++; continue; }
                if (c == '/' && At(_i + 1) == '/')
                {
                    var end = _text.IndexOf('\n', _i);
                    _i = end < 0 ? _text.Length : end + 1;
                    continue;
                }

                if (c == '/' && At(_i + 1) == '*')
                {
                    var end = _text.IndexOf("*/", _i + 2, StringComparison.Ordinal);
                    _i = end < 0 ? _text.Length : end + 2;
                    continue;
                }

                break;
            }

            return _i < _text.Length;
        }

        /// <summary>A quote ends the string only when what follows is structural.</summary>
        private bool ClosesString(int at)
        {
            var k = at + 1;
            while (k < _text.Length && char.IsWhiteSpace(_text[k])) k++;
            if (k >= _text.Length) return true;
            return _text[k] is ',' or '}' or ']' or ':' || (_text[k] == '/' && (At(k + 1) is '/' or '*'));
        }

        private string String()
        {
            var output = new StringBuilder();
            _i++;
            while (_i < _text.Length)
            {
                var c = _text[_i];
                if (c == '"')
                {
                    if (ClosesString(_i)) { _i++; return output.ToString(); }
                    output.Append('"');
                    _i++;
                    continue;
                }

                if (c != '\\')
                {
                    if (c != '\r') output.Append(c);
                    _i++;
                    continue;
                }

                if (_i + 1 >= _text.Length) break;
                var next = _text[_i + 1];
                if (next == 'u')
                {
                    var hex = Slice(_i + 2, 4);
                    if (hex.Length == 4 && hex.All(char.IsAsciiHexDigit))
                    {
                        output.Append((char)int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        _i += 6;
                    }
                    else if (hex.Length < 4) break;
                    else { output.Append('\\'); _i++; }
                    continue;
                }

                // \sin, \frac, \theta are LaTeX: an invalid escape keeps its
                // backslash, and so do \b \f \r \t when a letter follows.
                var latex = !"\"\\/bfnrt".Contains(next) || ("bfrt".Contains(next) && char.IsAsciiLetter(At(_i + 2)));
                if (latex) { output.Append('\\'); _i++; continue; }
                output.Append(next switch { 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => next });
                _i += 2;
            }

            Cut = true;
            return output.ToString();
        }

        /// <summary>Reads up to this level's comma or closer. Empty when it does
        /// not look like an expression, null when the text stops midway.</summary>
        private string? BareExpression()
        {
            if (!(char.IsAsciiLetterOrDigit(_text[_i]) || _text[_i] is '_' or '(' or '+' or '-' or '.')) return string.Empty;
            var depth = 0;
            var end = _i;
            for (; end < _text.Length; end++)
            {
                var c = _text[end];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (c == ',' && depth > 0) continue;
                else if (c is ',' or ']' or '}') break;
                else if (!(char.IsAsciiLetterOrDigit(c) || char.IsWhiteSpace(c) || c is '_' or '.' or '+' or '-' or '*' or '/' or '%' or '^'))
                    return string.Empty;
            }

            var code = _text[_i..end].Trim();
            _i = end;
            if (end < _text.Length) return code;
            Cut = true;
            return null;
        }

        private object? Literal()
        {
            var length = 0;
            while (length < 64 && _i + length < _text.Length
                   && !char.IsWhiteSpace(_text[_i + length]) && _text[_i + length] is not (',' or ']' or '}' or ':' or '"')) length++;
            var word = _text.Substring(_i, length);
            var ended = _i + length >= _text.Length;
            switch (word)
            {
                case "true": _i += length; return true;
                case "false": _i += length; return false;
                case "null": _i += length; return null;
            }

            if (NumberPattern().IsMatch(word) && !ArithmeticAhead().IsMatch(Slice(_i + length, 20)))
            {
                _i += length;
                if (ended) Cut = true;
                return double.Parse(word, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            var code = BareExpression();
            if (code is null) return Nothing;
            if (code.Length > 0) return "=" + code;
            if (ended) { _i = _text.Length; Cut = true; return Nothing; }
            var shown = word.Length > 0 ? word : _text[_i].ToString();
            throw new FormatException($"第 {_i + 1} 个字符附近无法识别「{(shown.Length > 20 ? shown[..20] : shown)}」");
        }

        private object? Value(int depth)
        {
            if (depth > MaxDepth) throw new FormatException("嵌套过深");
            if (!Skip()) { Cut = true; return Nothing; }
            return _text[_i] switch
            {
                '"' => String(),
                '{' => Object(depth),
                '[' => List(depth),
                _ => Literal(),
            };
        }

        /// <summary>Shared by both containers. True when this level is finished
        /// and its value can be returned as complete.</summary>
        private bool Finished(char close, char other, int depth, out bool stop)
        {
            stop = false;
            while (true)
            {
                if (!Skip())
                {
                    if (_closed) return true;
                    Cut = stop = true;
                    return false;
                }

                var c = _text[_i];
                if (c == close) { _i++; return true; }
                if (c == ',') { _i++; continue; }
                if (c != other) return false;
                // Miscounted brackets: the other kind of closer here means this
                // level's own was left out. At the top it is simply one too many.
                if (depth > 0) return true;
                _i++;
            }
        }

        private void RequireSeparator(char close)
        {
            if (Skip() && _text[_i] is not (',' or ']' or '}'))
                throw new FormatException($"第 {_i + 1} 个字符附近缺少逗号或「{close}」");
        }

        private List<object?> List(int depth)
        {
            var output = new List<object?>();
            _i++;
            while (true)
            {
                if (Finished(']', '}', depth, out var stop)) return output;
                if (stop) break;
                var item = Value(depth + 1);
                if (!Cut && item is string name && output.Count > 0 && output[^1] is Dictionary<string, object?> owner
                    && Skip() && _text[_i] == ':')
                {
                    // The previous object was closed too early; this field is still its own.
                    _i++;
                    var rest = Value(depth + 1);
                    if (!ReferenceEquals(rest, Nothing)) owner[name] = rest;
                    if (!Cut && Skip() && _text[_i] == '}') _i++;
                }
                else if (!ReferenceEquals(item, Nothing))
                {
                    output.Add(item);
                }

                if (Cut) break;
                RequireSeparator(']');
            }

            Partial.Add(output);
            return output;
        }

        private Dictionary<string, object?> Object(int depth)
        {
            var output = new Dictionary<string, object?>(StringComparer.Ordinal);
            _i++;
            while (true)
            {
                if (Finished('}', ']', depth, out var stop)) return output;
                if (stop) break;
                if (_text[_i] != '"') throw new FormatException($"第 {_i + 1} 个字符附近需要字段名");
                var key = String();
                if (Cut || !Skip()) { Cut = true; break; }
                if (_text[_i] != ':') throw new FormatException($"「{(key.Length > 20 ? key[..20] : key)}」后面缺少冒号");
                _i++;
                var item = Value(depth + 1);
                if (!ReferenceEquals(item, Nothing)) output[key] = item;
                if (Cut) break;
                RequireSeparator('}');
            }

            Partial.Add(output);
            return output;
        }
    }
}
