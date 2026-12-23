using System.Globalization;
using System.Text;

namespace MolaGPT.Presentation.Visuals;

public sealed class MolaUiExpressionException(string message) : Exception(message);

/// <summary>
/// The expression language of mola-ui 2.0: a subset of JavaScript expressions,
/// parsed into our own tree and interpreted. No statements, no assignment, and
/// only the functions listed here — nothing a model writes can reach anything
/// else.
///
/// Missing values stay missing: arithmetic on null gives null, and sums and
/// averages skip it instead of counting it as zero.
///
/// Values are the plain objects of <see cref="MolaUiReader"/>. Behaviour is
/// pinned by tests/MolaGPT.MolaUi/cases.json, shared with the web client.
/// </summary>
public sealed class MolaUiExpression
{
    private const int MaxSteps = 200_000;
    private const int MaxItems = 5_000;
    private const int MaxDepth = 64;
    private const double JsEpsilon = 2.220446049250313e-16;

    /// <summary>Resolves a name; false when there is no such name.</summary>
    public delegate bool Lookup(string name, out object? value);

    private delegate object? Function(object?[] args);

    private static readonly Dictionary<string, (MolaUiExpression? Expression, string? Error)> Cache = new(StringComparer.Ordinal);
    private readonly Node _root;

    private MolaUiExpression(Node root) => _root = root;

    public static MolaUiExpression Parse(string source)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(source, out var entry))
            {
                try
                {
                    entry = (new MolaUiExpression(new Parser(source).ParseAll()), null);
                }
                catch (MolaUiExpressionException ex)
                {
                    entry = (null, ex.Message);
                }

                if (Cache.Count >= 500) Cache.Clear();
                Cache[source] = entry;
            }

            return entry.Expression ?? throw new MolaUiExpressionException(entry.Error!);
        }
    }

    public object? Evaluate(Lookup lookup)
    {
        var result = new Interpreter(lookup).Run(_root, null);
        if (result is Function) throw new MolaUiExpressionException("表达式的结果不能是函数");
        return result;
    }

    // ---- tree -----------------------------------------------------------------

    private abstract record Node;
    private sealed record Constant(object? Value) : Node;
    private sealed record Name(string Id) : Node;
    private sealed record Negate(Node Operand) : Node;
    private sealed record Not(Node Operand) : Node;
    private sealed record If(Node Test, Node Yes, Node No) : Node;
    private sealed record ListOf(IReadOnlyList<Node> Items) : Node;
    private sealed record ObjectOf(IReadOnlyList<(string Key, Node Value)> Fields) : Node;
    private sealed record Arrow(IReadOnlyList<string> Names, Node Body) : Node;
    private sealed record Member(Node Target, Node Key) : Node;
    private sealed record Call(string Function, IReadOnlyList<Node> Args) : Node;
    private sealed record Binary(string Op, Node Left, Node Right) : Node;

    // ---- lexer ----------------------------------------------------------------

    private enum TokenKind { Number, Name, String, Op, End }

    private readonly record struct Token(TokenKind Kind, string Text, double Number = 0);

    private static readonly string[] Operators =
    [
        "===", "!==", "=>", "==", "!=", "<=", ">=", "&&", "||", "??", "**",
        "-", "+", "*", "/", "%", "^", "<", ">", "!", "?", ":", ".", ",", "(", ")", "[", "]", "{", "}",
    ];

    private static bool IsNameStart(char c) =>
        char.IsAsciiLetter(c) || c is '_' or '$' or (>= '\u0370' and <= '\u03ff') or (>= '\u4e00' and <= '\u9fff');

    private static List<Token> Tokenize(string source)
    {
        var text = new StringBuilder(source)
            .Replace('−', '-').Replace('–', '-').Replace('—', '-').Replace('×', '*').Replace('·', '*')
            .Replace('÷', '/').Replace('（', '(').Replace('）', ')').ToString();
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])))
            {
                var start = i;
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                if (i < text.Length && text[i] == '.')
                {
                    i++;
                    while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                }

                if (i < text.Length && (text[i] is 'e' or 'E'))
                {
                    var j = i + 1;
                    if (j < text.Length && (text[j] is '+' or '-')) j++;
                    if (j < text.Length && char.IsAsciiDigit(text[j]))
                    {
                        while (j < text.Length && char.IsAsciiDigit(text[j])) j++;
                        i = j;
                    }
                }

                tokens.Add(new Token(TokenKind.Number, text[start..i], double.Parse(text[start..i], NumberStyles.Float, CultureInfo.InvariantCulture)));
                continue;
            }

            if (IsNameStart(c))
            {
                var start = i;
                while (i < text.Length && (IsNameStart(text[i]) || char.IsAsciiDigit(text[i]))) i++;
                tokens.Add(new Token(TokenKind.Name, text[start..i]));
                continue;
            }

            if (c is '"' or '\'')
            {
                // Only quotes and backslashes are escapes; \sin keeps its backslash.
                var value = new StringBuilder();
                var j = i + 1;
                for (; j < text.Length && text[j] != c; j++)
                {
                    if (text[j] == '\\' && j + 1 < text.Length)
                    {
                        if (text[j + 1] is not ('"' or '\'' or '\\')) value.Append('\\');
                        j++;
                    }

                    value.Append(text[j]);
                }

                if (j >= text.Length) throw new MolaUiExpressionException($"不支持的字符「{c}」");
                tokens.Add(new Token(TokenKind.String, value.ToString()));
                i = j + 1;
                continue;
            }

            var op = Operators.FirstOrDefault(o => string.CompareOrdinal(text, i, o, 0, o.Length) == 0)
                ?? throw new MolaUiExpressionException($"不支持的字符「{c}」");
            tokens.Add(new Token(TokenKind.Op, op));
            i += op.Length;
        }

        tokens.Add(new Token(TokenKind.End, string.Empty));
        return tokens;
    }

    // ---- parser ---------------------------------------------------------------

    private sealed class Parser(string source)
    {
        private static readonly string[][] Levels =
        [
            ["??"], ["||"], ["&&"], ["==", "!=", "===", "!=="], ["<", "<=", ">", ">="], ["+", "-"], ["*", "/", "%"],
        ];

        private readonly List<Token> _tokens = Tokenize(source);
        private int _at;
        private int _depth;

        public Node ParseAll()
        {
            var node = Expression();
            if (_tokens[_at].Kind != TokenKind.End) throw new MolaUiExpressionException($"无法理解「{_tokens[_at].Text}」");
            return node;
        }

        private bool Is(string op) => _tokens[_at].Kind == TokenKind.Op && _tokens[_at].Text == op;

        private bool Accept(string op)
        {
            if (!Is(op)) return false;
            _at++;
            return true;
        }

        private void Expect(string op)
        {
            if (!Accept(op)) throw new MolaUiExpressionException($"缺少「{op}」");
        }

        /// <summary>name => … or (a, b) => …; null, consuming nothing, for anything else.</summary>
        private Node? TryArrow()
        {
            bool IsOp(int index, string op) => _tokens[index].Kind == TokenKind.Op && _tokens[index].Text == op;
            var k = _at;
            var names = new List<string>();
            if (_tokens[k].Kind == TokenKind.Name)
            {
                names.Add(_tokens[k++].Text);
            }
            else if (IsOp(k, "("))
            {
                k++;
                while (_tokens[k].Kind == TokenKind.Name)
                {
                    names.Add(_tokens[k++].Text);
                    if (IsOp(k, ",")) k++;
                    else break;
                }

                if (!IsOp(k, ")")) return null;
                k++;
            }
            else
            {
                return null;
            }

            if (!IsOp(k, "=>")) return null;
            _at = k + 1;
            return new Arrow(names, Expression());
        }

        private Node Expression()
        {
            if (++_depth > MaxDepth) throw new MolaUiExpressionException("表达式嵌套过深");
            var node = TryArrow();
            if (node is null)
            {
                node = BinaryLevel(0);
                if (Accept("?"))
                {
                    var yes = Expression();
                    Expect(":");
                    node = new If(node, yes, Expression());
                }
            }

            _depth--;
            return node;
        }

        private Node BinaryLevel(int level)
        {
            if (level == Levels.Length) return Unary();
            var left = BinaryLevel(level + 1);
            while (_tokens[_at].Kind == TokenKind.Op && Levels[level].Contains(_tokens[_at].Text))
            {
                var op = _tokens[_at++].Text;
                left = new Binary(op, left, BinaryLevel(level + 1));
            }

            return left;
        }

        private Node Unary()
        {
            if (Accept("-")) return new Negate(Unary());
            if (Accept("+")) return Unary();
            if (Accept("!")) return new Not(Unary());
            var operand = Postfix();
            // ^ is power here, as in the plots; there is no xor.
            return Accept("^") || Accept("**") ? new Binary("^", operand, Unary()) : operand;
        }

        private List<Node> Arguments()
        {
            var list = new List<Node>();
            if (Accept(")")) return list;
            do list.Add(Expression());
            while (Accept(","));
            Expect(")");
            return list;
        }

        private Node Postfix()
        {
            var node = Primary();
            while (true)
            {
                if (Accept("."))
                {
                    var name = _tokens[_at++];
                    if (name.Kind != TokenKind.Name) throw new MolaUiExpressionException("「.」后面需要字段名");
                    var math = node is Name { Id: "Math" };
                    // rows.filter(…) is filter(rows, …); Math.round(…) is round(…).
                    if (Accept("(")) node = new Call(name.Text, math ? Arguments() : [node, .. Arguments()]);
                    else node = math ? new Name(name.Text.ToLowerInvariant()) : new Member(node, new Constant(name.Text));
                }
                else if (Accept("["))
                {
                    var key = Expression();
                    Expect("]");
                    node = new Member(node, key);
                }
                else if (node is Name called && Accept("("))
                {
                    node = new Call(called.Id, Arguments());
                }
                else
                {
                    return node;
                }
            }
        }

        private Node Primary()
        {
            var token = _tokens[_at++];
            switch (token.Kind)
            {
                case TokenKind.Number: return new Constant(token.Number);
                case TokenKind.String: return new Constant(token.Text);
                case TokenKind.Name:
                    return token.Text switch
                    {
                        "true" => new Constant(true),
                        "false" => new Constant(false),
                        "null" or "undefined" => new Constant(null),
                        _ => new Name(token.Text),
                    };
                case TokenKind.End: throw new MolaUiExpressionException("表达式不完整");
            }

            switch (token.Text)
            {
                case "(":
                {
                    var inner = Expression();
                    Expect(")");
                    return inner;
                }
                case "[":
                {
                    var items = new List<Node>();
                    while (!Accept("]"))
                    {
                        items.Add(Expression());
                        if (!Accept(",") && !Is("]")) throw new MolaUiExpressionException("缺少「]」");
                    }

                    return new ListOf(items);
                }
                case "{":
                {
                    var fields = new List<(string, Node)>();
                    while (!Accept("}"))
                    {
                        var key = _tokens[_at++];
                        if (key.Kind is not (TokenKind.Name or TokenKind.String)) throw new MolaUiExpressionException("对象字段名无效");
                        fields.Add((key.Text, Accept(":") ? Expression() : new Name(key.Text)));
                        if (!Accept(",") && !Is("}")) throw new MolaUiExpressionException("缺少「}」");
                    }

                    return new ObjectOf(fields);
                }
                default: throw new MolaUiExpressionException($"无法理解「{token.Text}」");
            }
        }
    }

    // ---- interpreter ----------------------------------------------------------

    private sealed record Scope(Dictionary<string, object?> Values, Scope? Parent);

    private sealed class Interpreter(Lookup lookup)
    {
        private int _steps;

        public object? Run(Node node, Scope? locals)
        {
            if (++_steps > MaxSteps) throw new MolaUiExpressionException("计算量过大");
            switch (node)
            {
                case Constant c: return c.Value;
                case Name n: return Resolve(n.Id, locals);
                case Negate n: return -Num(Run(n.Operand, locals));
                case Not n: return !Truthy(Run(n.Operand, locals));
                case If f: return Run(Truthy(Run(f.Test, locals)) ? f.Yes : f.No, locals);
                case ListOf l: return l.Items.Select(item => Run(item, locals)).ToList();
                case ObjectOf o:
                {
                    var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (key, value) in o.Fields) map[key] = Run(value, locals);
                    return map;
                }
                case Arrow a:
                    return (Function)(args =>
                    {
                        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (var i = 0; i < a.Names.Count; i++) values[a.Names[i]] = i < args.Length ? args[i] : null;
                        return Run(a.Body, new Scope(values, locals));
                    });
                case Member m: return Get(Run(m.Target, locals), Run(m.Key, locals));
                case Call c:
                {
                    if (!Functions.TryGetValue(c.Function, out var function)) throw new MolaUiExpressionException($"没有函数 {c.Function}");
                    var args = c.Args.Select(arg => Run(arg, locals)).ToArray();
                    if (c.Function is "map" or "filter" or "find" or "some" or "every" or "reduce" && (args.Length < 2 || args[1] is not Function))
                        throw new MolaUiExpressionException($"{c.Function} 的第二个参数要写成 x => …");
                    var result = function(args);
                    return result is double number && !double.IsFinite(number) ? null : result;
                }
                case Binary b: return Operate(b, locals);
                default: throw new InvalidOperationException();
            }
        }

        private object? Resolve(string name, Scope? locals)
        {
            for (var scope = locals; scope is not null; scope = scope.Parent)
                if (scope.Values.TryGetValue(name, out var local)) return local;
            if (lookup(name, out var value)) return value;
            return name switch
            {
                "pi" or "PI" => Math.PI,
                "e" or "E" => Math.E,
                _ => throw new MolaUiExpressionException($"没有定义「{name}」"),
            };
        }

        private object? Operate(Binary b, Scope? locals)
        {
            var left = Run(b.Left, locals);
            switch (b.Op)
            {
                case "&&": return Truthy(left) ? Run(b.Right, locals) : left;
                case "||": return Truthy(left) ? left : Run(b.Right, locals);
                case "??": return left ?? Run(b.Right, locals);
            }

            var right = Run(b.Right, locals);
            switch (b.Op)
            {
                case "==" or "===": return Same(left, right);
                case "!=" or "!==": return !Same(left, right);
                case "<": return left is not null && right is not null && Compare(left, right) < 0;
                case "<=": return left is not null && right is not null && Compare(left, right) <= 0;
                case ">": return left is not null && right is not null && Compare(left, right) > 0;
                case ">=": return left is not null && right is not null && Compare(left, right) >= 0;
                case "+" when left is string || right is string: return Text(left) + Text(right);
            }

            if (left is null || right is null) return null;
            var x = Num(left);
            var y = Num(right);
            return b.Op switch
            {
                "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, "%" => x % y,
                _ => Math.Pow(x, y),
            };
        }

        private static object? Get(object? target, object? key)
        {
            switch (target)
            {
                case string s when key is "length": return (double)s.Length;
                case List<object?> l when key is "length": return (double)l.Count;
                case string s: return Index(key, s.Length) is { } i ? s[i].ToString() : null;
                case List<object?> l: return Index(key, l.Count) is { } k ? l[k] : null;
                case Dictionary<string, object?> map: return map.GetValueOrDefault(Text(key));
                default: return null;
            }
        }

        private static int? Index(object? key, int count)
        {
            var k = Num(key);
            return k >= 0 && k < count && k == Math.Floor(k) ? (int)k : null;
        }
    }

    // ---- values ---------------------------------------------------------------

    private static List<object?> Items(object? value) => value switch
    {
        List<object?> list => list,
        null => [],
        _ => [value],
    };

    public static double Num(object? value) => value switch
    {
        double d => d,
        bool b => b ? 1 : 0,
        string s when double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => double.NaN,
    };

    public static bool Truthy(object? value) => value switch
    {
        null => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length > 0,
        List<object?> l => l.Count > 0,
        _ => true,
    };

    /// <summary>The value as text, numbers the way JavaScript writes them.</summary>
    public static string Text(object? value)
    {
        switch (value)
        {
            case null: return string.Empty;
            case string s: return s;
            case bool b: return b ? "true" : "false";
            case List<object?> l: return string.Join(",", l.Select(Text));
            case double d: return NumberText(d);
            default: return MolaUiReader.ToJson(value).GetRawText();
        }
    }

    private static string NumberText(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";
        if (value == 0) return "0";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var e = text.IndexOf('E', StringComparison.Ordinal);
        if (e < 0) return text;
        var abs = Math.Abs(value);
        if (abs is >= 1e-6 and < 1e21)
            return decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        var exponent = int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return $"{text[..e]}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent)}";
    }

    private static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is double x && b is double y) return x == y;
        if (a is List<object?> or Dictionary<string, object?> || b is List<object?> or Dictionary<string, object?>) return ReferenceEquals(a, b);
        return string.Equals(Text(a), Text(b), StringComparison.Ordinal);
    }

    private static readonly CompareInfo Chinese = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    private static double Compare(object? a, object? b) => a is double x && b is double y
        ? x - y
        : Chinese.Compare(Text(a), Text(b), CompareOptions.NumericOrdering);

    // ---- functions ------------------------------------------------------------

    private static object? Arg(object?[] args, int index) => index < args.Length ? args[index] : null;

    /// <summary>Totals take a list or the numbers themselves; missing values are skipped.</summary>
    private static List<double> Numbers(object?[] args) =>
        (args is [List<object?> list] ? list : args.AsEnumerable()).Where(v => v is not null and not "").Select(Num).ToList();

    private static Function Unary(Func<double, double> f) => args => f(Num(Arg(args, 0)));

    private static Function Total(Func<List<double>, double> f) => args => Numbers(args) is { Count: > 0 } values ? f(values) : null;

    private static double Round(double value, double digits)
    {
        var p = Math.Pow(10, digits);
        return Math.Floor((value + JsEpsilon * (double.IsNaN(value) ? 0 : Math.Sign(value))) * p + 0.5) / p;
    }

    private static readonly Dictionary<string, Function> Functions = Build();

    private static Dictionary<string, Function> Build()
    {
        static Function Fn(object? value) => (Function)value!;
        static List<object?> List(object?[] args) => Items(Arg(args, 0));
        static object? Pass(Function fn, object? item, int index) => fn([item, (double)index]);

        var f = new Dictionary<string, Function>(StringComparer.Ordinal)
        {
            ["abs"] = Unary(Math.Abs), ["sqrt"] = Unary(Math.Sqrt), ["cbrt"] = Unary(Math.Cbrt), ["exp"] = Unary(Math.Exp),
            ["sign"] = Unary(v => double.IsNaN(v) ? v : Math.Sign(v)),
            ["sin"] = Unary(Math.Sin), ["cos"] = Unary(Math.Cos), ["tan"] = Unary(Math.Tan),
            ["asin"] = Unary(Math.Asin), ["acos"] = Unary(Math.Acos), ["atan"] = Unary(Math.Atan),
            ["atan2"] = a => Math.Atan2(Num(Arg(a, 0)), Num(Arg(a, 1))),
            ["sinh"] = Unary(Math.Sinh), ["cosh"] = Unary(Math.Cosh), ["tanh"] = Unary(Math.Tanh),
            ["floor"] = Unary(Math.Floor), ["ceil"] = Unary(Math.Ceiling), ["trunc"] = Unary(Math.Truncate),
            ["rad"] = Unary(v => v * Math.PI / 180), ["deg"] = Unary(v => v * 180 / Math.PI),
            ["ln"] = Unary(Math.Log), ["lg"] = Unary(Math.Log10), ["log10"] = Unary(Math.Log10), ["log2"] = Unary(Math.Log2),
            ["log"] = a => a.Length < 2 ? Math.Log(Num(Arg(a, 0))) : Math.Log(Num(a[0])) / Math.Log(Num(a[1])),
            ["pow"] = a => Math.Pow(Num(Arg(a, 0)), Num(Arg(a, 1))),
            ["hypot"] = a => Math.Sqrt(a.Sum(v => Num(v) * Num(v))),
            ["mod"] = a => (Num(Arg(a, 0)) % Num(Arg(a, 1)) + Num(Arg(a, 1))) % Num(Arg(a, 1)),
            ["round"] = a => Round(Num(Arg(a, 0)), a.Length < 2 ? 0 : Num(a[1])),
            ["clamp"] = a => Math.Min(Num(Arg(a, 2)), Math.Max(Num(Arg(a, 1)), Num(Arg(a, 0)))),
            ["min"] = Total(v => v.Aggregate(Math.Min)), ["max"] = Total(v => v.Aggregate(Math.Max)),
            ["sum"] = a => Numbers(a).Sum(),
            ["avg"] = Total(v => v.Sum() / v.Count),
            ["median"] = Total(v =>
            {
                v.Sort();
                var m = v.Count / 2;
                return v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2;
            }),
            ["count"] = a => (double)List(a).Count,
            ["len"] = a => Arg(a, 0) is string s ? s.Length : (double)List(a).Count,
            ["map"] = a => List(a).Select((item, i) => Pass(Fn(a[1]), item, i)).ToList(),
            ["filter"] = a => List(a).Where((item, i) => Truthy(Pass(Fn(a[1]), item, i))).ToList(),
            ["find"] = a => List(a).Where((item, i) => Truthy(Pass(Fn(a[1]), item, i))).FirstOrDefault(),
            ["some"] = a => List(a).Where((item, i) => Truthy(Pass(Fn(a[1]), item, i))).Any(),
            ["every"] = a => !List(a).Where((item, i) => !Truthy(Pass(Fn(a[1]), item, i))).Any(),
            ["reduce"] = a =>
            {
                var acc = a.Length > 2 ? a[2] : 0d;
                var i = 0;
                foreach (var item in List(a)) acc = Fn(a[1])([acc, item, (double)i++]);
                return acc;
            },
            // sort(rows, r => r.sales) ascending; "desc" as the third argument reverses it.
            ["sort"] = a =>
            {
                var keyed = List(a).Select(item => (Item: item, Key: Arg(a, 1) is Function by ? Pass(by, item, 0) : item));
                var sign = Arg(a, 2) is "desc" ? -1 : 1;
                return keyed.OrderBy(p => p.Key, Comparer<object?>.Create((x, y) => Math.Sign(Compare(x, y)) * sign)).Select(p => p.Item).ToList();
            },
            ["reverse"] = a => Enumerable.Reverse(List(a)).ToList(),
            ["slice"] = Slice,
            ["concat"] = a => a.All(v => v is string) ? string.Concat(a) : a.SelectMany(Items).ToList(),
            ["unique"] = a => List(a).Distinct().ToList(),
            ["includes"] = a => Arg(a, 0) is string s ? s.Contains(Text(Arg(a, 1)), StringComparison.Ordinal) : List(a).Any(v => Same(v, Arg(a, 1))),
            ["indexOf"] = a => (double)List(a).FindIndex(v => Same(v, Arg(a, 1))),
            ["join"] = a => string.Join(a.Length < 2 ? "、" : Text(a[1]), List(a).Select(Text)),
            ["range"] = Range,
            ["number"] = a => Num(Arg(a, 0)),
            ["str"] = a => Text(Arg(a, 0)),
            ["fmt"] = a => MolaUiFormat.Format(Arg(a, 0), Arg(a, 1) as string),
            ["toFixed"] = a => double.IsFinite(Num(Arg(a, 0)))
                ? Num(a[0]).ToString("F" + (int)Math.Clamp(a.Length < 2 ? 0 : Num(a[1]), 0, 20), CultureInfo.InvariantCulture)
                : "—",
        };
        f["mean"] = f["average"] = f["avg"];
        f["Number"] = f["number"];
        f["String"] = f["toString"] = f["str"];
        return f;
    }

    private static object? Slice(object?[] args)
    {
        var count = Arg(args, 0) is string s ? s.Length : Items(Arg(args, 0)).Count;
        int Position(object? value, int fallback)
        {
            if (value is null) return fallback;
            var n = Num(value);
            if (double.IsNaN(n)) return 0;
            n = Math.Truncate(n);
            return (int)Math.Clamp(n < 0 ? count + n : n, 0, count);
        }

        var from = Position(Arg(args, 1), 0);
        var length = Math.Max(0, Position(Arg(args, 2), count) - from);
        return Arg(args, 0) is string text ? text.Substring(from, length) : Items(Arg(args, 0)).GetRange(from, length);
    }

    private static object? Range(object?[] args)
    {
        var start = Num(Arg(args, 0));
        var step = args.Length < 3 ? 1 : Num(args[2]);
        var count = Math.Floor((Num(Arg(args, 1)) - start) / step + 1e-9) + 1;
        if (!double.IsFinite(count) || count > MaxItems) throw new MolaUiExpressionException("range 的项数过多");
        // Twelve significant digits: 0.1 + 0.2 is 0.3 on an axis.
        return Enumerable.Range(0, (int)Math.Max(0, count))
            .Select(k => (object?)double.Parse((start + k * step).ToString("E11", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture))
            .ToList();
    }
}

/// <summary>Number formats of mola-ui 2.0: fixed:2, int, percent:1 (0.25 →
/// 25.0%), currency:CNY, duration and pace (seconds), compact (万 / 亿).</summary>
public static class MolaUiFormat
{
    public static string Format(object? value, string? format = null)
    {
        var text = FormatText(value, format);
        // −0.0 is noise from floating point, not a sign worth showing.
        return value is double && text.StartsWith('-') && !text.Any(c => c is >= '1' and <= '9') && text.Any(c => c == '0') && !text.Contains(':')
            ? text[1..]
            : text;
    }

    private static string FormatText(object? value, string? format)
    {
        switch (value)
        {
            case null or "": return "—";
            case bool b: return b ? "是" : "否";
            case List<object?> list: return string.Join("、", list.Select(item => Format(item, format)));
            case Dictionary<string, object?>: return MolaUiExpression.Text(value);
            case double d when !double.IsFinite(d): return "—";
        }

        var n = value is double number ? number : string.IsNullOrEmpty(format) ? double.NaN : MolaUiExpression.Num(value);
        if (!double.IsFinite(n)) return MolaUiExpression.Text(value);

        var parts = (format ?? string.Empty).Split(':');
        var arg = parts.Length > 1 ? parts[1] : string.Empty;
        var sign = n < 0 ? "-" : string.Empty;
        var abs = Math.Abs(n);
        switch (parts[0])
        {
            case "fixed" or "decimal": return Group(n, Digits(arg, 2), Digits(arg, 2));
            case "int": return Group(n, 0, 0);
            case "percent": return Group(n * 100, Digits(arg, 1), Digits(arg, 1)) + "%";
            case "currency":
            {
                var digits = Digits(parts.Length > 2 ? parts[2] : string.Empty, 2);
                var symbol = arg switch { "CNY" or "JPY" or "" => "¥", "USD" => "$", "EUR" => "€", "GBP" => "£", _ => arg };
                return sign + symbol + Group(abs, digits, digits);
            }
            case "duration":
            {
                var s = Math.Floor(abs + 0.5);
                var h = Math.Floor(s / 3600);
                var minutes = Math.Floor(s % 3600 / 60);
                return h > 0 ? $"{sign}{h:0}:{minutes:00}:{s % 60:00}" : $"{sign}{minutes:0}:{s % 60:00}";
            }
            case "pace":
            {
                var s = Math.Floor(abs + 0.5);
                return $"{sign}{Math.Floor(s / 60):0}′{s % 60:00}″";
            }
            case "compact":
                return abs >= 1e8 ? Group(n / 1e8, 0, 2) + " 亿" : abs >= 1e4 ? Group(n / 1e4, 0, 2) + " 万" : Group(n, 0, 2);
            default:
                return abs != 0 && (abs is >= 1e15 or < 1e-6)
                    ? n.ToString("0.00e+0", CultureInfo.InvariantCulture)
                    : Group(n, 0, abs >= 100 ? 2 : abs >= 1 ? 3 : 6);
        }
    }

    private static int Digits(string text, int fallback) => text.Length == 1 && char.IsAsciiDigit(text[0]) ? text[0] - '0' : fallback;

    /// <summary>Rounds the number as it is written, half away from zero: 1.005
    /// is 1.01, although the double behind it is a hair less.</summary>
    private static string Group(double value, int min, int max)
    {
        var pattern = "#,##0" + (max > 0 ? "." + new string('0', min) + new string('#', max - min) : string.Empty);
        return decimal.TryParse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
            ? Math.Round(exact, max, MidpointRounding.AwayFromZero).ToString(pattern, CultureInfo.InvariantCulture)
            : value.ToString(pattern, CultureInfo.InvariantCulture);
    }
}
