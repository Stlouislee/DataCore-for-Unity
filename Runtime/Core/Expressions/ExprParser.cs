using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AroAro.DataCore.Expressions
{
    enum TokenKind
    {
        End, Number, Text, Identifier, Column,
        Plus, Minus, Star, Slash, Percent,
        Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
        And, Or, Not, If, True, False, Null,
        LeftParen, RightParen, Comma
    }

    readonly struct Token
    {
        public readonly TokenKind Kind;
        public readonly string Text;
        public readonly double Number;
        public readonly int Position;

        public Token(TokenKind kind, string text, double number, int position)
        {
            Kind = kind;
            Text = text;
            Number = number;
            Position = position;
        }
    }

    /// <summary>Turns formula text into tokens.</summary>
    static class ExprLexer
    {
        static readonly Dictionary<string, TokenKind> s_Keywords =
            new(StringComparer.OrdinalIgnoreCase)
        {
            ["and"] = TokenKind.And,
            ["or"] = TokenKind.Or,
            ["not"] = TokenKind.Not,
            ["if"] = TokenKind.If,
            ["true"] = TokenKind.True,
            ["false"] = TokenKind.False,
            ["null"] = TokenKind.Null
        };

        /// <summary>Whether a bare name would be read as a keyword rather than a column.</summary>
        internal static bool IsReservedWord(string word) => s_Keywords.ContainsKey(word);

        internal static bool TryTokenize(string source, out List<Token> tokens, out string error)
        {
            tokens = new List<Token>();
            error = null;
            int i = 0;

            while (i < source.Length)
            {
                char c = source[i];

                if (char.IsWhiteSpace(c)) { i++; continue; }

                switch (c)
                {
                    case '+': tokens.Add(new Token(TokenKind.Plus, "+", 0, i++)); continue;
                    case '-': tokens.Add(new Token(TokenKind.Minus, "-", 0, i++)); continue;
                    case '*': tokens.Add(new Token(TokenKind.Star, "*", 0, i++)); continue;
                    case '/': tokens.Add(new Token(TokenKind.Slash, "/", 0, i++)); continue;
                    case '%': tokens.Add(new Token(TokenKind.Percent, "%", 0, i++)); continue;
                    case '(': tokens.Add(new Token(TokenKind.LeftParen, "(", 0, i++)); continue;
                    case ')': tokens.Add(new Token(TokenKind.RightParen, ")", 0, i++)); continue;
                    case ',': tokens.Add(new Token(TokenKind.Comma, ",", 0, i++)); continue;

                    case '=':
                        // "==" accepted as well as "=", since both are habits people arrive with.
                        i++;
                        if (i < source.Length && source[i] == '=') i++;
                        tokens.Add(new Token(TokenKind.Equal, "=", 0, i));
                        continue;

                    case '!':
                        if (i + 1 < source.Length && source[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.NotEqual, "!=", 0, i));
                            i += 2;
                            continue;
                        }
                        error = $"Unexpected '!' at position {i}. Did you mean '!='?";
                        return false;

                    case '<':
                        if (i + 1 < source.Length && source[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.LessOrEqual, "<=", 0, i)); i += 2;
                        }
                        else if (i + 1 < source.Length && source[i + 1] == '>')
                        {
                            // SQL's inequality, which many users type by reflex.
                            tokens.Add(new Token(TokenKind.NotEqual, "<>", 0, i)); i += 2;
                        }
                        else
                        {
                            tokens.Add(new Token(TokenKind.Less, "<", 0, i)); i++;
                        }
                        continue;

                    case '>':
                        if (i + 1 < source.Length && source[i + 1] == '=')
                        {
                            tokens.Add(new Token(TokenKind.GreaterOrEqual, ">=", 0, i)); i += 2;
                        }
                        else
                        {
                            tokens.Add(new Token(TokenKind.Greater, ">", 0, i)); i++;
                        }
                        continue;

                    case '\'':
                    case '"':
                    {
                        if (!TryReadQuoted(source, ref i, c, out string literal, out error))
                        {
                            return false;
                        }
                        tokens.Add(new Token(TokenKind.Text, literal, 0, i));
                        continue;
                    }

                    case '[':
                    {
                        // Bracketed column names, so that "Unit Price" and "Revenue (USD)" work.
                        int close = source.IndexOf(']', i + 1);
                        if (close < 0)
                        {
                            error = $"Unclosed '[' at position {i}.";
                            return false;
                        }
                        string columnName = source.Substring(i + 1, close - i - 1);
                        if (columnName.Length == 0)
                        {
                            error = $"Empty column reference at position {i}.";
                            return false;
                        }
                        tokens.Add(new Token(TokenKind.Column, columnName, 0, i));
                        i = close + 1;
                        continue;
                    }
                }

                if (char.IsDigit(c) || (c == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1])))
                {
                    int start = i;
                    while (i < source.Length && (char.IsDigit(source[i]) || source[i] == '.')) i++;

                    // Exponent notation, so 1e6 parses.
                    if (i < source.Length && (source[i] == 'e' || source[i] == 'E'))
                    {
                        int save = i;
                        i++;
                        if (i < source.Length && (source[i] == '+' || source[i] == '-')) i++;
                        if (i < source.Length && char.IsDigit(source[i]))
                        {
                            while (i < source.Length && char.IsDigit(source[i])) i++;
                        }
                        else
                        {
                            i = save;
                        }
                    }

                    string numberText = source.Substring(start, i - start);
                    if (!double.TryParse(
                            numberText, NumberStyles.Float, CultureInfo.InvariantCulture,
                            out double value))
                    {
                        error = $"'{numberText}' is not a valid number.";
                        return false;
                    }

                    tokens.Add(new Token(TokenKind.Number, numberText, value, start));
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) i++;
                    string word = source.Substring(start, i - start);

                    tokens.Add(s_Keywords.TryGetValue(word, out TokenKind keyword)
                        ? new Token(keyword, word, 0, start)
                        : new Token(TokenKind.Identifier, word, 0, start));
                    continue;
                }

                error = $"Unexpected character '{c}' at position {i}.";
                return false;
            }

            tokens.Add(new Token(TokenKind.End, string.Empty, 0, source.Length));
            return true;
        }

        /// <summary>
        /// Reads a quoted string, treating a doubled quote as an escaped one.
        /// </summary>
        /// <remarks>
        /// Doubling rather than backslashes, matching SQL and spreadsheets — <c>'it''s'</c> — so
        /// that a Windows path or a regex in a literal does not need mangling.
        /// </remarks>
        static bool TryReadQuoted(
            string source, ref int i, char quote, out string literal, out string error)
        {
            literal = null;
            error = null;
            int start = i;
            i++;                                    // opening quote

            var sb = new StringBuilder();
            while (true)
            {
                if (i >= source.Length)
                {
                    error = $"Unclosed string starting at position {start}.";
                    return false;
                }

                char c = source[i];
                if (c == quote)
                {
                    if (i + 1 < source.Length && source[i + 1] == quote)
                    {
                        sb.Append(quote);
                        i += 2;
                        continue;
                    }

                    i++;                            // closing quote
                    literal = sb.ToString();
                    return true;
                }

                sb.Append(c);
                i++;
            }
        }
    }

    /// <summary>
    /// Parses a calculated-field formula into an <see cref="Expr"/> tree.
    /// </summary>
    /// <remarks>
    /// Recursive descent with conventional precedence: <c>or</c> below <c>and</c> below comparison
    /// below additive below multiplicative below unary. Failure is always a message naming a
    /// position, because the user is writing this by hand in a headset and "syntax error" alone
    /// would leave them nowhere to go.
    /// </remarks>
    public static class ExprParser
    {
        /// <summary>
        /// Parses a formula, and optionally checks it against a schema.
        /// </summary>
        /// <param name="source">The formula text.</param>
        /// <param name="schema">
        /// Column types to validate against. Pass <c>null</c> to parse without checking, which is
        /// useful for editing a formula whose dataset is not to hand.
        /// </param>
        /// <param name="expression">The parsed tree.</param>
        /// <param name="resultType">What the formula produces.</param>
        /// <param name="error">A message naming what is wrong and where.</param>
        public static bool TryParse(
            string source,
            IReadOnlyDictionary<string, ColumnType> schema,
            out Expr expression,
            out ExprType resultType,
            out string error)
        {
            expression = null;
            resultType = ExprType.Any;

            if (string.IsNullOrWhiteSpace(source))
            {
                error = "The formula is empty.";
                return false;
            }

            if (!ExprLexer.TryTokenize(source, out List<Token> tokens, out error))
            {
                return false;
            }

            int position = 0;
            if (!TryParseOr(tokens, ref position, out expression, out error))
            {
                return false;
            }

            if (tokens[position].Kind != TokenKind.End)
            {
                error = $"Unexpected '{tokens[position].Text}' at position {tokens[position].Position}.";
                expression = null;
                return false;
            }

            if (!expression.TryResolveType(schema, out resultType, out error))
            {
                expression = null;
                return false;
            }

            return true;
        }

        static bool TryParseOr(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (!TryParseAnd(t, ref i, out expr, out error)) return false;

            while (t[i].Kind == TokenKind.Or)
            {
                i++;
                if (!TryParseAnd(t, ref i, out Expr right, out error)) { expr = null; return false; }
                expr = new BinaryExpr(BinaryOp.Or, expr, right);
            }

            return true;
        }

        static bool TryParseAnd(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (!TryParseComparison(t, ref i, out expr, out error)) return false;

            while (t[i].Kind == TokenKind.And)
            {
                i++;
                if (!TryParseComparison(t, ref i, out Expr right, out error)) { expr = null; return false; }
                expr = new BinaryExpr(BinaryOp.And, expr, right);
            }

            return true;
        }

        static bool TryParseComparison(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (!TryParseAdditive(t, ref i, out expr, out error)) return false;

            // Non-associative on purpose: `a < b < c` reads as mathematics but means something else
            // in nearly every language, so it is refused rather than quietly misinterpreted.
            BinaryOp? op = t[i].Kind switch
            {
                TokenKind.Equal => BinaryOp.Equal,
                TokenKind.NotEqual => BinaryOp.NotEqual,
                TokenKind.Less => BinaryOp.Less,
                TokenKind.LessOrEqual => BinaryOp.LessOrEqual,
                TokenKind.Greater => BinaryOp.Greater,
                TokenKind.GreaterOrEqual => BinaryOp.GreaterOrEqual,
                _ => null
            };

            if (op == null)
            {
                return true;
            }

            int opPosition = t[i].Position;
            i++;
            if (!TryParseAdditive(t, ref i, out Expr right, out error)) { expr = null; return false; }
            expr = new BinaryExpr(op.Value, expr, right);

            if (IsComparison(t[i].Kind))
            {
                error = $"Cannot chain comparisons at position {t[i].Position}. "
                      + $"Write 'a < b and b < c' instead.";
                expr = null;
                return false;
            }

            _ = opPosition;
            return true;
        }

        static bool IsComparison(TokenKind k)
            => k == TokenKind.Equal || k == TokenKind.NotEqual
            || k == TokenKind.Less || k == TokenKind.LessOrEqual
            || k == TokenKind.Greater || k == TokenKind.GreaterOrEqual;

        static bool TryParseAdditive(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (!TryParseMultiplicative(t, ref i, out expr, out error)) return false;

            while (t[i].Kind == TokenKind.Plus || t[i].Kind == TokenKind.Minus)
            {
                BinaryOp op = t[i].Kind == TokenKind.Plus ? BinaryOp.Add : BinaryOp.Subtract;
                i++;
                if (!TryParseMultiplicative(t, ref i, out Expr right, out error))
                {
                    expr = null; return false;
                }
                expr = new BinaryExpr(op, expr, right);
            }

            return true;
        }

        static bool TryParseMultiplicative(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (!TryParseUnary(t, ref i, out expr, out error)) return false;

            while (t[i].Kind == TokenKind.Star || t[i].Kind == TokenKind.Slash
                   || t[i].Kind == TokenKind.Percent)
            {
                BinaryOp op = t[i].Kind switch
                {
                    TokenKind.Star => BinaryOp.Multiply,
                    TokenKind.Slash => BinaryOp.Divide,
                    _ => BinaryOp.Modulo
                };
                i++;
                if (!TryParseUnary(t, ref i, out Expr right, out error)) { expr = null; return false; }
                expr = new BinaryExpr(op, expr, right);
            }

            return true;
        }

        static bool TryParseUnary(List<Token> t, ref int i, out Expr expr, out string error)
        {
            if (t[i].Kind == TokenKind.Minus)
            {
                i++;
                if (!TryParseUnary(t, ref i, out Expr operand, out error)) { expr = null; return false; }
                expr = new UnaryExpr(false, operand);
                return true;
            }

            if (t[i].Kind == TokenKind.Not)
            {
                i++;
                if (!TryParseUnary(t, ref i, out Expr operand, out error)) { expr = null; return false; }
                expr = new UnaryExpr(true, operand);
                return true;
            }

            return TryParsePrimary(t, ref i, out expr, out error);
        }

        static bool TryParsePrimary(List<Token> t, ref int i, out Expr expr, out string error)
        {
            expr = null;
            error = null;
            Token token = t[i];

            switch (token.Kind)
            {
                case TokenKind.Number:
                    i++;
                    expr = new LiteralExpr(ExprValue.Number(token.Number));
                    return true;

                case TokenKind.Text:
                    i++;
                    expr = new LiteralExpr(ExprValue.Text(token.Text));
                    return true;

                case TokenKind.True:
                    i++;
                    expr = new LiteralExpr(ExprValue.True);
                    return true;

                case TokenKind.False:
                    i++;
                    expr = new LiteralExpr(ExprValue.False);
                    return true;

                case TokenKind.Null:
                    i++;
                    expr = new LiteralExpr(ExprValue.Missing);
                    return true;

                case TokenKind.Column:
                    i++;
                    expr = new ColumnExpr(token.Text);
                    return true;

                case TokenKind.LeftParen:
                {
                    i++;
                    if (!TryParseOr(t, ref i, out expr, out error)) return false;
                    if (t[i].Kind != TokenKind.RightParen)
                    {
                        error = $"Expected ')' at position {t[i].Position}.";
                        expr = null;
                        return false;
                    }
                    i++;
                    return true;
                }

                case TokenKind.If:
                {
                    i++;
                    if (!TryParseArguments(t, ref i, "if", out List<Expr> args, out error))
                    {
                        return false;
                    }
                    if (args.Count != 3)
                    {
                        error = $"if() takes 3 arguments — a test, a value when true, and a value "
                              + $"when false — but got {args.Count}.";
                        return false;
                    }
                    expr = new ConditionalExpr(args[0], args[1], args[2]);
                    return true;
                }

                case TokenKind.Identifier:
                {
                    // A name followed by '(' is a call; otherwise it is a bare column reference.
                    if (t[i + 1].Kind == TokenKind.LeftParen)
                    {
                        string name = token.Text;
                        if (!ExprFunctions.Exists(name))
                        {
                            error = $"Unknown function '{name}' at position {token.Position}.";
                            return false;
                        }

                        i++;
                        if (!TryParseArguments(t, ref i, name, out List<Expr> args, out error))
                        {
                            return false;
                        }

                        expr = new FunctionExpr(name, args);
                        return true;
                    }

                    i++;
                    expr = new ColumnExpr(token.Text);
                    return true;
                }

                case TokenKind.End:
                    error = "The formula ends unexpectedly.";
                    return false;

                default:
                    error = $"Unexpected '{token.Text}' at position {token.Position}.";
                    return false;
            }
        }

        /// <summary>Parses a parenthesised, comma-separated argument list.</summary>
        static bool TryParseArguments(
            List<Token> t, ref int i, string functionName, out List<Expr> args, out string error)
        {
            args = new List<Expr>();
            error = null;

            if (t[i].Kind != TokenKind.LeftParen)
            {
                error = $"Expected '(' after '{functionName}' at position {t[i].Position}.";
                return false;
            }

            i++;

            if (t[i].Kind == TokenKind.RightParen)
            {
                i++;
                return true;
            }

            while (true)
            {
                if (!TryParseOr(t, ref i, out Expr arg, out error))
                {
                    args = null;
                    return false;
                }

                args.Add(arg);

                if (t[i].Kind == TokenKind.Comma) { i++; continue; }

                if (t[i].Kind == TokenKind.RightParen)
                {
                    i++;
                    return true;
                }

                error = $"Expected ',' or ')' in {functionName}() at position {t[i].Position}.";
                args = null;
                return false;
            }
        }
    }
}
