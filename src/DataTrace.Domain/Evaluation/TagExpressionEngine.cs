using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>数学表达式求值结果；成功时 Value 保证为有限数值。</summary>
public readonly record struct ExpressionResult(bool Ok, double Value, string? Error)
{
    public static ExpressionResult Success(double value) => new(true, value, null);

    public static ExpressionResult Fail(string error) => new(false, 0, error);
}

/// <summary>
/// 计算点位/条件表达式引擎：只接受白名单内的运算符与函数，禁止属性访问、赋值、反射或任意方法调用。
/// 支持 + - * / ^、括号、比较（&gt; &lt; &gt;= &lt;= == !=）与逻辑（&amp;&amp; || !），
/// 函数白名单：AVG / MIN / MAX / SUM / ABS / SQRT / POW / ROUND。
/// 变量必须是允许引用点位名称（区分大小写不敏感匹配）。
/// </summary>
public static class TagExpressionEngine
{
    public static readonly IReadOnlyList<string> AllowedFunctions =
        ["AVG", "MIN", "MAX", "SUM", "ABS", "SQRT", "POW", "ROUND"];

    public const int MaxExpressionLength = 512;
    public const int MaxNestingDepth = 32;

    private static readonly HashSet<string> FunctionSet = new(AllowedFunctions, StringComparer.OrdinalIgnoreCase);

    public static ExpressionResult Evaluate(
        string? expression,
        IReadOnlyDictionary<string, double?>? variables,
        out IReadOnlyList<string> referencedVariables)
    {
        referencedVariables = [];
        var parse = Parse(expression, variables?.Keys ?? Enumerable.Empty<string>());
        if (parse.Error is not null || parse.Root is null)
        {
            return ExpressionResult.Fail(parse.Error ?? "表达式为空");
        }

        referencedVariables = parse.References;
        try
        {
            var value = parse.Root.Evaluate(variables);
            if (!double.IsFinite(value))
            {
                return ExpressionResult.Fail("计算结果不是有限数值");
            }

            return ExpressionResult.Success(value);
        }
        catch (ExpressionEvaluationException ex)
        {
            return ExpressionResult.Fail(ex.Message);
        }
    }

    /// <summary>校验表达式：语法、白名单函数、变量是否都存在于 allowedVariables 中。</summary>
    public static string? Validate(
        string? expression,
        IEnumerable<string> allowedVariables,
        out IReadOnlyList<string> referencedVariables)
    {
        var parse = Parse(expression, allowedVariables);
        referencedVariables = parse.References;
        return parse.Error;
    }

    /// <summary>条件表达式求值：空条件视为满足；非零视为满足。</summary>
    public static bool TryEvaluateCondition(
        string? condition,
        IReadOnlyDictionary<string, double?>? variables,
        out bool satisfied,
        out string? error)
    {
        satisfied = true;
        error = null;
        if (string.IsNullOrWhiteSpace(condition))
        {
            return true;
        }

        var result = Evaluate(condition, variables, out _);
        if (!result.Ok)
        {
            satisfied = false;
            error = $"条件表达式错误：{result.Error}";
            return false;
        }

        satisfied = Math.Abs(result.Value) > 1e-12;
        return true;
    }

    private sealed record ParseResult(ExpressionNode? Root, string? Error, IReadOnlyList<string> References);

    private static ParseResult Parse(string? expression, IEnumerable<string> allowedVariables)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return new ParseResult(null, "表达式不能为空", []);
        }

        var text = expression.Trim();
        if (text.Length > MaxExpressionLength)
        {
            return new ParseResult(null, $"表达式过长（最多 {MaxExpressionLength} 个字符）", []);
        }

        var allowed = new HashSet<string>(
            allowedVariables.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var tokenize = Tokenize(text);
        if (tokenize.Error is not null)
        {
            return new ParseResult(null, tokenize.Error, []);
        }

        var parser = new Parser(tokenize.Tokens, allowed);
        var root = parser.ParseExpression();
        if (root is null || parser.Error is not null)
        {
            return new ParseResult(null, parser.Error ?? "表达式语法错误", []);
        }

        if (!parser.AtEnd)
        {
            return new ParseResult(null, $"表达式在第 {parser.Peek().Position + 1} 个字符处有多余内容", []);
        }

        return new ParseResult(root, null, parser.References.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private enum TokenKind
    {
        Number,
        Identifier,
        Operator,
        LeftParen,
        RightParen,
        Comma
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position, double Number = 0);

    private static (IReadOnlyList<Token> Tokens, string? Error) Tokenize(string text)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < text.Length)
        {
            var ch = text[index];
            if (char.IsWhiteSpace(ch))
            {
                index++;
                continue;
            }

            if (char.IsDigit(ch) || (ch == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1])))
            {
                var start = index;
                while (index < text.Length && (char.IsDigit(text[index]) || text[index] == '.'))
                {
                    index++;
                }

                if (index < text.Length && (text[index] == 'e' || text[index] == 'E'))
                {
                    var exponentStart = index;
                    index++;
                    if (index < text.Length && (text[index] == '+' || text[index] == '-'))
                    {
                        index++;
                    }

                    var digitsStart = index;
                    while (index < text.Length && char.IsDigit(text[index]))
                    {
                        index++;
                    }

                    if (digitsStart == index)
                    {
                        return ([], $"表达式第 {exponentStart + 1} 个字符处的科学计数法格式不正确");
                    }
                }

                var numberText = text[start..index];
                if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    || !double.IsFinite(number))
                {
                    return ([], $"表达式中的数字「{numberText}」不合法");
                }

                tokens.Add(new Token(TokenKind.Number, numberText, start, number));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = index;
                index++;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                {
                    index++;
                }

                tokens.Add(new Token(TokenKind.Identifier, text[start..index], start));
                continue;
            }

            if (ch == '(')
            {
                tokens.Add(new Token(TokenKind.LeftParen, "(", index));
                index++;
                continue;
            }

            if (ch == ')')
            {
                tokens.Add(new Token(TokenKind.RightParen, ")", index));
                index++;
                continue;
            }

            if (ch == ',')
            {
                tokens.Add(new Token(TokenKind.Comma, ",", index));
                index++;
                continue;
            }

            if (index + 1 < text.Length)
            {
                var two = text.Substring(index, 2);
                if (two is ">=" or "<=" or "==" or "!=" or "&&" or "||")
                {
                    tokens.Add(new Token(TokenKind.Operator, two, index));
                    index += 2;
                    continue;
                }
            }

            if (ch is '+' or '-' or '*' or '/' or '^' or '>' or '<' or '!')
            {
                tokens.Add(new Token(TokenKind.Operator, ch.ToString(), index));
                index++;
                continue;
            }

            return ([], $"表达式包含不允许的字符「{ch}」（第 {index + 1} 个字符）；仅允许数字、点位名称、白名单运算符与函数");
        }

        if (tokens.Count == 0)
        {
            return ([], "表达式不能为空");
        }

        return (tokens, null);
    }

    private sealed class Parser
    {
        private readonly IReadOnlyList<Token> _tokens;
        private readonly HashSet<string> _allowedVariables;
        private int _index;
        private int _depth;

        public Parser(IReadOnlyList<Token> tokens, HashSet<string> allowedVariables)
        {
            _tokens = tokens;
            _allowedVariables = allowedVariables;
        }

        public string? Error { get; private set; }

        public HashSet<string> References { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool AtEnd => _index >= _tokens.Count;

        public Token Peek() => AtEnd ? new Token(TokenKind.Operator, "", 0) : _tokens[_index];

        public ExpressionNode? ParseExpression()
        {
            var node = ParseOr();
            if (Error is not null || node is null)
            {
                return null;
            }

            return node;
        }

        private bool MatchOperator(string op)
        {
            if (!AtEnd && _tokens[_index].Kind == TokenKind.Operator && _tokens[_index].Text == op)
            {
                _index++;
                return true;
            }

            return false;
        }

        private ExpressionNode? ParseOr()
        {
            var left = ParseAnd();
            while (Error is null && MatchOperator("||"))
            {
                var right = ParseAnd();
                left = right is null ? null : new BinaryNode("||", left!, right);
            }

            return left;
        }

        private ExpressionNode? ParseAnd()
        {
            var left = ParseComparison();
            while (Error is null && MatchOperator("&&"))
            {
                var right = ParseComparison();
                left = right is null ? null : new BinaryNode("&&", left!, right);
            }

            return left;
        }

        private ExpressionNode? ParseComparison()
        {
            var left = ParseAdditive();
            if (Error is not null || left is null)
            {
                return null;
            }

            if (!AtEnd && _tokens[_index].Kind == TokenKind.Operator
                && _tokens[_index].Text is ">" or "<" or ">=" or "<=" or "==" or "!=")
            {
                var op = _tokens[_index].Text;
                _index++;
                var right = ParseAdditive();
                return right is null ? null : new BinaryNode(op, left, right);
            }

            return left;
        }

        private ExpressionNode? ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (Error is null && (Peek().Text is "+" or "-") && Peek().Kind == TokenKind.Operator)
            {
                var op = _tokens[_index].Text;
                _index++;
                var right = ParseMultiplicative();
                left = right is null ? null : new BinaryNode(op, left!, right);
            }

            return left;
        }

        private ExpressionNode? ParseMultiplicative()
        {
            var left = ParseUnary();
            while (Error is null && (Peek().Text is "*" or "/") && Peek().Kind == TokenKind.Operator)
            {
                var op = _tokens[_index].Text;
                _index++;
                var right = ParseUnary();
                left = right is null ? null : new BinaryNode(op, left!, right);
            }

            return left;
        }

        private ExpressionNode? ParseUnary()
        {
            if (!AtEnd && _tokens[_index].Kind == TokenKind.Operator && _tokens[_index].Text is "+" or "-" or "!")
            {
                var op = _tokens[_index].Text;
                _index++;
                var operand = ParseUnary();
                return operand is null ? null : new UnaryNode(op, operand);
            }

            return ParsePower();
        }

        private ExpressionNode? ParsePower()
        {
            var left = ParsePrimary();
            if (Error is not null || left is null)
            {
                return null;
            }

            if (MatchOperator("^"))
            {
                var right = ParseUnary();
                return right is null ? null : new BinaryNode("^", left, right);
            }

            return left;
        }

        private ExpressionNode? ParsePrimary()
        {
            if (AtEnd)
            {
                Error = "表达式不完整";
                return null;
            }

            var token = _tokens[_index];
            if (token.Kind == TokenKind.Number)
            {
                _index++;
                return new NumberNode(token.Number);
            }

            if (token.Kind == TokenKind.LeftParen)
            {
                if (++_depth > MaxNestingDepth)
                {
                    Error = "表达式括号嵌套过深";
                    return null;
                }

                _index++;
                var inner = ParseOr();
                _depth--;
                if (inner is null)
                {
                    return null;
                }

                if (AtEnd || _tokens[_index].Kind != TokenKind.RightParen)
                {
                    Error = "表达式缺少右括号";
                    return null;
                }

                _index++;
                return inner;
            }

            if (token.Kind == TokenKind.Identifier)
            {
                _index++;
                var identifier = token.Text;
                if (!AtEnd && _tokens[_index].Kind == TokenKind.LeftParen)
                {
                    if (!FunctionSet.Contains(identifier))
                    {
                        Error = $"不允许的函数「{identifier}」（仅支持 {string.Join("/", AllowedFunctions)}）";
                        return null;
                    }

                    _index++;
                    var args = new List<ExpressionNode>();
                    if (!AtEnd && _tokens[_index].Kind == TokenKind.RightParen)
                    {
                        _index++;
                    }
                    else
                    {
                        while (true)
                        {
                            var argument = ParseOr();
                            if (argument is null)
                            {
                                return null;
                            }

                            args.Add(argument);
                            if (AtEnd)
                            {
                                Error = $"函数 {identifier.ToUpperInvariant()} 缺少右括号";
                                return null;
                            }

                            if (_tokens[_index].Kind == TokenKind.Comma)
                            {
                                _index++;
                                continue;
                            }

                            if (_tokens[_index].Kind == TokenKind.RightParen)
                            {
                                _index++;
                                break;
                            }

                            Error = $"函数 {identifier.ToUpperInvariant()} 的参数分隔不正确";
                            return null;
                        }
                    }

                    var normalized = identifier.ToUpperInvariant();
                    if (!ValidateFunctionArity(normalized, args.Count, out var arityError))
                    {
                        Error = arityError;
                        return null;
                    }

                    return new CallNode(normalized, args);
                }

                if (!_allowedVariables.Contains(identifier))
                {
                    Error = $"表达式引用了不存在或不允许的点位「{identifier}」";
                    return null;
                }

                References.Add(identifier);
                return new VariableNode(identifier);
            }

            Error = $"表达式在第 {token.Position + 1} 个字符处语法错误";
            return null;
        }

        private static bool ValidateFunctionArity(string function, int count, out string error)
        {
            error = "";
            var valid = function switch
            {
                "ABS" or "SQRT" => count == 1,
                "POW" => count == 2,
                "ROUND" => count is 1 or 2,
                "AVG" or "MIN" or "MAX" or "SUM" => count >= 1,
                _ => false
            };
            if (!valid)
            {
                error = $"函数 {function} 的参数个数不正确";
            }

            return valid;
        }
    }

    private sealed class ExpressionEvaluationException(string message) : Exception(message);

    private abstract class ExpressionNode
    {
        public abstract double Evaluate(IReadOnlyDictionary<string, double?>? variables);
    }

    private sealed class NumberNode(double value) : ExpressionNode
    {
        public override double Evaluate(IReadOnlyDictionary<string, double?>? variables) => value;
    }

    private sealed class VariableNode(string name) : ExpressionNode
    {
        public override double Evaluate(IReadOnlyDictionary<string, double?>? variables)
        {
            if (variables is null)
            {
                throw new ExpressionEvaluationException($"点位「{name}」没有可用读数");
            }

            double? value = null;
            foreach (var pair in variables)
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    break;
                }
            }

            if (value is not { } number || !double.IsFinite(number))
            {
                throw new ExpressionEvaluationException($"点位「{name}」未读到有效数值");
            }

            return number;
        }
    }

    private sealed class UnaryNode(string op, ExpressionNode operand) : ExpressionNode
    {
        public override double Evaluate(IReadOnlyDictionary<string, double?>? variables)
        {
            var value = operand.Evaluate(variables);
            return op switch
            {
                "+" => value,
                "-" => -value,
                "!" => IsTruthy(value) ? 0 : 1,
                _ => throw new ExpressionEvaluationException($"不支持的运算符「{op}」")
            };
        }

        private static bool IsTruthy(double value) => Math.Abs(value) > 1e-12;
    }

    private sealed class BinaryNode(string op, ExpressionNode left, ExpressionNode right) : ExpressionNode
    {
        public override double Evaluate(IReadOnlyDictionary<string, double?>? variables)
        {
            var a = left.Evaluate(variables);
            var b = right.Evaluate(variables);
            var result = op switch
            {
                "+" => a + b,
                "-" => a - b,
                "*" => a * b,
                "/" => Math.Abs(b) <= 1e-15
                    ? throw new ExpressionEvaluationException("除零保护：除数不能为 0")
                    : a / b,
                "^" => Math.Pow(a, b),
                ">" => a > b ? 1 : 0,
                "<" => a < b ? 1 : 0,
                ">=" => a >= b ? 1 : 0,
                "<=" => a <= b ? 1 : 0,
                "==" => Math.Abs(a - b) <= 1e-9 ? 1 : 0,
                "!=" => Math.Abs(a - b) > 1e-9 ? 1 : 0,
                "&&" => IsTruthy(a) && IsTruthy(b) ? 1 : 0,
                "||" => IsTruthy(a) || IsTruthy(b) ? 1 : 0,
                _ => throw new ExpressionEvaluationException($"不支持的运算符「{op}」")
            };
            if (!double.IsFinite(result))
            {
                throw new ExpressionEvaluationException("计算结果溢出或不是有限数值");
            }

            return result;
        }

        private static bool IsTruthy(double value) => Math.Abs(value) > 1e-12;
    }

    private sealed class CallNode(string function, IReadOnlyList<ExpressionNode> arguments) : ExpressionNode
    {
        public override double Evaluate(IReadOnlyDictionary<string, double?>? variables)
        {
            var values = arguments.Select(arg => arg.Evaluate(variables)).ToArray();
            double result;
            switch (function)
            {
                case "AVG":
                    result = values.Average();
                    break;
                case "MIN":
                    result = values.Min();
                    break;
                case "MAX":
                    result = values.Max();
                    break;
                case "SUM":
                    result = values.Sum();
                    break;
                case "ABS":
                    result = Math.Abs(values[0]);
                    break;
                case "SQRT":
                    if (values[0] < 0)
                    {
                        throw new ExpressionEvaluationException("SQRT 的参数不能为负数");
                    }

                    result = Math.Sqrt(values[0]);
                    break;
                case "POW":
                    result = Math.Pow(values[0], values[1]);
                    break;
                case "ROUND":
                    {
                        var digits = values.Length > 1 ? values[1] : 0;
                        if (!double.IsFinite(digits) || digits < 0 || digits > 15 || Math.Abs(digits - Math.Round(digits)) > 1e-9)
                        {
                            throw new ExpressionEvaluationException("ROUND 的小数位数必须是 0~15 的整数");
                        }

                        result = Math.Round(values[0], (int)Math.Round(digits), MidpointRounding.AwayFromZero);
                        break;
                    }
                default:
                    throw new ExpressionEvaluationException($"不允许的函数「{function}」");
            }

            if (!double.IsFinite(result))
            {
                throw new ExpressionEvaluationException("计算结果溢出或不是有限数值");
            }

            return result;
        }
    }
}
