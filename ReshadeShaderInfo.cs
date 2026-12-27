using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReShadeInjector
{
    /// <summary>A setting an effect declares with "uniform ... &lt; ui_... &gt; = default;".</summary>
    public class ShaderUniform
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Label { get; set; }
        public string Tooltip { get; set; }
        public string Category { get; set; }
        public string UiType { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public double? Step { get; set; }
        public List<string> Items { get; set; }
        public string Default { get; set; }
        /// <summary>ui_text: a block of help text some effects attach to a (dummy) setting.</summary>
        public string Text { get; set; }
        /// <summary>ui_category_closed: the effect wants this group collapsed at first.</summary>
        public bool CategoryClosed { get; set; }

        public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Name : Label.Trim();

        /// <summary>
        /// A "setting" that only exists to show text (ui_type = "radio" with no items, or a blank label with ui_text):
        /// it has no value to edit.
        /// </summary>
        public bool IsTextOnly =>
            (Items == null || Items.Count == 0) && !IsBool && Min == null &&
            (string.Equals(UiType, "radio", StringComparison.OrdinalIgnoreCase) ||
             (string.IsNullOrWhiteSpace(Label) && !string.IsNullOrWhiteSpace(Text)));
        public bool IsBool => Type == "bool";
        public bool IsNumber => Type == "float" || Type == "int" || Type == "uint";
        public bool IsInteger => Type == "int" || Type == "uint";
    }

    /// <summary>Reads the user-facing settings out of an effect's source, so a preset can be edited with real sliders and dropdowns.</summary>
    public static class ReshadeShaderInfo
    {
        // uniform <type> <name> [< annotations >] [= default] ;
        private static readonly Regex Declaration = new Regex(
            "\\buniform\\s+(?<type>[A-Za-z_][A-Za-z0-9_]*)\\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\\s*" +
            "(?:<(?<ann>(?:[^>\"]|\"(?:[^\"\\\\]|\\\\.)*\")*)>)?\\s*" +
            "(?:=\\s*(?<def>[^;]+))?;",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex Annotation = new Regex(
            "(?<key>[A-Za-z_][A-Za-z0-9_]*)\\s*=\\s*(?<val>\"(?:[^\"\\\\]|\\\\.)*\"(?=\\s*;)|[^;]+?)\\s*;",
            RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// Settings an effect declares, in source order. Anything that cannot be understood is simply left out.
        /// Preprocessor lines are handled the way ReShade does it: #if / #else branches that are off are ignored and
        /// #define macros are expanded inside the annotations, so "ui_items = SOME_MACRO" or "ui_label = CONCAT(...)"
        /// come out as the real text instead of the macro's name.
        /// </summary>
        public static List<ShaderUniform> Parse(string source)
        {
            var result = new List<ShaderUniform>();
            if (string.IsNullOrEmpty(source)) return result;

            Dictionary<string, ShaderMacro> macros;
            string text;
            try { text = Preprocess(source, out macros); }
            catch
            {
                macros = new Dictionary<string, ShaderMacro>(StringComparer.Ordinal);
                text = StripComments(source);
            }

            // Settings that are declared through a macro (#define SLIDER(n, ...) uniform float n < ... >;): expand the whole text.
            try
            {
                if (macros.Values.Any(m => m.Body != null && m.Body.IndexOf("uniform", StringComparison.Ordinal) >= 0) && text.Length < 3000000)
                    text = Expand(text, macros, new HashSet<string>(StringComparer.Ordinal), 0);
            }
            catch { }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in Declaration.Matches(text))
            {
                var uniform = new ShaderUniform { Name = m.Groups["name"].Value, Type = m.Groups["type"].Value };
                var def = m.Groups["def"].Success ? m.Groups["def"].Value.Trim() : null;
                uniform.Default = CleanDefault(def == null ? null : SafeExpand(def, macros));

                var skip = false;
                if (m.Groups["ann"].Success)
                {
                    foreach (Match a in Annotation.Matches(m.Groups["ann"].Value))
                    {
                        var key = a.Groups["key"].Value;
                        var raw = a.Groups["val"].Value;
                        switch (key)
                        {
                            case "source": skip = true; break; // provided by ReShade (frame time, random...), not a setting
                            case "ui_label": uniform.Label = Text(raw, macros, false); break;
                            case "ui_tooltip": uniform.Tooltip = Text(raw, macros, true); break;
                            case "ui_text": uniform.Text = Text(raw, macros, true); break;
                            case "ui_category": uniform.Category = Text(raw, macros, false); break;
                            case "ui_category_closed":
                            {
                                var closed = Number(raw, macros);
                                uniform.CategoryClosed = closed.HasValue && Math.Abs(closed.Value) > 1e-12;
                                break;
                            }
                            case "ui_type": uniform.UiType = Text(raw, macros, false); break;
                            case "ui_min": uniform.Min = Number(raw, macros); break;
                            case "ui_max": uniform.Max = Number(raw, macros); break;
                            case "ui_step": uniform.Step = Number(raw, macros); break;
                            case "ui_items":
                            {
                                var items = Text(raw, macros, false);
                                if (items != null)
                                    uniform.Items = items.Split(new[] { "\\0" }, StringSplitOptions.None).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                                break;
                            }
                        }
                    }
                }

                if (skip) continue;
                // ui_type = "none" hides a uniform in ReShade too.
                if (string.Equals(uniform.UiType, "none", StringComparison.OrdinalIgnoreCase)) continue;
                // A uniform with no ui_ annotation at all is not shown by ReShade either.
                if (uniform.UiType == null && uniform.Label == null && uniform.Min == null && uniform.Items == null && uniform.Text == null) continue;
                if (!seen.Add(uniform.Name)) continue; // declared twice (two #if branches): the first one counts
                result.Add(uniform);
            }
            return result;
        }

        // ---- A small preprocessor ------------------------------------------------------------------------------

        private sealed class ShaderMacro
        {
            public string Name;
            public List<string> Params;   // null: plain macro; otherwise function-like
            public bool Variadic;
            public string Body;
            public bool IsFunction { get { return Params != null; } }
        }

        private sealed class Cond
        {
            public bool ParentActive;
            public bool Taken;
            public bool Active;
        }

        private static readonly Regex Directive = new Regex(@"^(?<name>[A-Za-z_]+)\s*(?<rest>.*)$", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex DefineLine = new Regex(
            @"^(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\((?<params>[^)]*)\))?[ \t]*(?<body>.*)$", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex DefinedOp = new Regex(@"\bdefined\s*(?:\(\s*(?<a>[A-Za-z_][A-Za-z0-9_]*)\s*\)|(?<b>[A-Za-z_][A-Za-z0-9_]*))", RegexOptions.Compiled);
        private static readonly Regex Continuation = new Regex(@"\\[ \t]*\r?\n", RegexOptions.Compiled);

        /// <summary>Removes comments and the preprocessor lines (and the branches that are switched off) and collects the macros.</summary>
        private static string Preprocess(string source, out Dictionary<string, ShaderMacro> macros)
        {
            macros = new Dictionary<string, ShaderMacro>(StringComparer.Ordinal);
            // What ReShade defines itself; effects test these.
            macros["__RESHADE__"] = new ShaderMacro { Name = "__RESHADE__", Body = "60500" };
            macros["__RENDERER__"] = new ShaderMacro { Name = "__RENDERER__", Body = "0xB000" };
            macros["__VENDOR__"] = new ShaderMacro { Name = "__VENDOR__", Body = "0" };

            var text = Continuation.Replace(StripComments(source), " ");
            var output = new StringBuilder(text.Length);
            var stack = new Stack<Cond>();
            Func<bool> isActive = () => stack.Count == 0 || stack.Peek().Active;

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] != '#')
                {
                    if (isActive()) output.Append(line);
                    output.Append('\n');
                    continue;
                }

                var dm = Directive.Match(trimmed.Substring(1).TrimStart());
                var name = dm.Success ? dm.Groups["name"].Value : string.Empty;
                var rest = dm.Success ? dm.Groups["rest"].Value.Trim() : string.Empty;
                output.Append('\n');

                switch (name)
                {
                    case "if":
                    case "ifdef":
                    case "ifndef":
                    {
                        var parent = isActive();
                        bool cond;
                        if (!parent) cond = false;
                        else if (name == "if") cond = EvalCondition(rest, macros);
                        else
                        {
                            var defined = macros.ContainsKey(FirstWord(rest));
                            cond = name == "ifdef" ? defined : !defined;
                        }
                        stack.Push(new Cond { ParentActive = parent, Taken = cond, Active = parent && cond });
                        break;
                    }
                    case "elif":
                    {
                        if (stack.Count == 0) break;
                        var c = stack.Peek();
                        if (!c.ParentActive || c.Taken) c.Active = false;
                        else { var cond = EvalCondition(rest, macros); c.Active = cond; c.Taken = cond; }
                        break;
                    }
                    case "else":
                    {
                        if (stack.Count == 0) break;
                        var c = stack.Peek();
                        if (!c.ParentActive || c.Taken) c.Active = false;
                        else { c.Active = true; c.Taken = true; }
                        break;
                    }
                    case "endif":
                        if (stack.Count > 0) stack.Pop();
                        break;
                    case "define":
                    {
                        if (!isActive()) break;
                        var d = DefineLine.Match(rest);
                        if (!d.Success) break;
                        var macro = new ShaderMacro { Name = d.Groups["name"].Value, Body = d.Groups["body"].Value.Trim() };
                        if (d.Groups["params"].Success)
                        {
                            macro.Params = d.Groups["params"].Value.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                            if (macro.Params.Count > 0 && macro.Params[macro.Params.Count - 1] == "...")
                            {
                                macro.Variadic = true;
                                macro.Params.RemoveAt(macro.Params.Count - 1);
                            }
                        }
                        macros[macro.Name] = macro;
                        break;
                    }
                    case "undef":
                        if (isActive()) macros.Remove(FirstWord(rest));
                        break;
                }
            }
            return output.ToString();
        }

        private static string FirstWord(string s)
        {
            var m = Regex.Match(s ?? string.Empty, @"[A-Za-z_][A-Za-z0-9_]*");
            return m.Success ? m.Value : string.Empty;
        }

        /// <summary>Strips // and /* */ comments, leaving string literals alone (a "//" inside a string is text). Newlines stay.</summary>
        private static string StripComments(string s)
        {
            var sb = new StringBuilder(s.Length);
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '"')
                {
                    var end = SkipString(s, i);
                    sb.Append(s, i, end - i);
                    i = end;
                }
                else if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
                {
                    while (i < s.Length && s[i] != '\n') i++;
                }
                else if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < s.Length && !(s[i] == '*' && s[i + 1] == '/'))
                    {
                        if (s[i] == '\n') sb.Append('\n');
                        i++;
                    }
                    i = Math.Min(s.Length, i + 2);
                    sb.Append(' ');
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }

        /// <summary>Index just after the string literal that starts at <paramref name="start"/> (a string never runs over a line end).</summary>
        private static int SkipString(string s, int start)
        {
            var i = start + 1;
            while (i < s.Length)
            {
                var d = s[i];
                if (d == '\\' && i + 1 < s.Length) { i += 2; continue; }
                i++;
                if (d == '"' || d == '\n') break;
            }
            return i;
        }

        private static string SafeExpand(string value, Dictionary<string, ShaderMacro> macros)
        {
            try { return Expand(value, macros, new HashSet<string>(StringComparer.Ordinal), 0); }
            catch { return value; }
        }

        /// <summary>Expands the macros in <paramref name="text"/> (plain and function-like, with # and ##).</summary>
        private static string Expand(string text, Dictionary<string, ShaderMacro> macros, HashSet<string> active, int depth)
        {
            if (string.IsNullOrEmpty(text) || macros.Count == 0 || depth > 16) return text;
            var sb = new StringBuilder(text.Length + 16);
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (c == '"')
                {
                    var end = SkipString(text, i);
                    sb.Append(text, i, end - i);
                    i = end;
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    var start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                    var name = text.Substring(start, i - start);
                    ShaderMacro macro;
                    if (!active.Contains(name) && macros.TryGetValue(name, out macro))
                    {
                        if (!macro.IsFunction)
                        {
                            active.Add(name);
                            sb.Append(Expand(macro.Body, macros, active, depth + 1));
                            active.Remove(name);
                            continue;
                        }

                        var j = i;
                        while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                        List<string> args;
                        int after;
                        if (j < text.Length && text[j] == '(' && TryReadArgs(text, j, out args, out after))
                        {
                            var body = Substitute(macro, args, macros, active, depth);
                            active.Add(name);
                            sb.Append(Expand(body, macros, active, depth + 1));
                            active.Remove(name);
                            i = after;
                            continue;
                        }
                    }
                    sb.Append(name);
                }
                else if (char.IsDigit(c))
                {
                    // 0x1F, 1.0f, 2e3: one token, never a macro name
                    var start = i;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '.' || text[i] == '_')) i++;
                    sb.Append(text, start, i - start);
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }

        /// <summary>Reads "(a, b, c)" starting at the opening parenthesis; commas inside nested parentheses or strings do not split.</summary>
        private static bool TryReadArgs(string text, int open, out List<string> args, out int after)
        {
            args = new List<string>();
            after = open;
            var depth = 0;
            var current = new StringBuilder();
            var i = open;
            while (i < text.Length)
            {
                var c = text[i];
                if (c == '"')
                {
                    var end = SkipString(text, i);
                    current.Append(text, i, end - i);
                    i = end;
                    continue;
                }
                if (c == '(')
                {
                    if (depth > 0) current.Append(c);
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        args.Add(current.ToString().Trim());
                        after = i + 1;
                        return true;
                    }
                    current.Append(c);
                }
                else if (c == ',' && depth == 1)
                {
                    args.Add(current.ToString().Trim());
                    current.Clear();
                }
                else current.Append(c);
                i++;
            }
            return false;
        }

        /// <summary>Puts the arguments into a function-like macro's body (# makes a string, ## glues pieces together).</summary>
        private static string Substitute(ShaderMacro macro, List<string> args, Dictionary<string, ShaderMacro> macros, HashSet<string> active, int depth)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var k = 0; k < macro.Params.Count; k++)
                map[macro.Params[k]] = k < args.Count ? args[k] : string.Empty;
            if (macro.Variadic)
                map["__VA_ARGS__"] = string.Join(", ", args.Skip(macro.Params.Count));

            var body = macro.Body ?? string.Empty;
            var sb = new StringBuilder(body.Length + 32);
            var pasteNext = false;
            var i = 0;
            while (i < body.Length)
            {
                var c = body[i];
                if (c == '"')
                {
                    var end = SkipString(body, i);
                    sb.Append(body, i, end - i);
                    i = end;
                    pasteNext = false;
                }
                else if (c == '#' && i + 1 < body.Length && body[i + 1] == '#')
                {
                    // glue: drop the spaces on both sides of the ##
                    var len = sb.Length;
                    while (len > 0 && char.IsWhiteSpace(sb[len - 1])) len--;
                    sb.Length = len;
                    i += 2;
                    while (i < body.Length && char.IsWhiteSpace(body[i])) i++;
                    pasteNext = true;
                }
                else if (c == '#')
                {
                    var j = i + 1;
                    while (j < body.Length && char.IsWhiteSpace(body[j])) j++;
                    var start = j;
                    while (j < body.Length && (char.IsLetterOrDigit(body[j]) || body[j] == '_')) j++;
                    string value;
                    if (j > start && map.TryGetValue(body.Substring(start, j - start), out value))
                    {
                        sb.Append('"').Append(value.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
                        i = j;
                    }
                    else
                    {
                        sb.Append(c);
                        i++;
                    }
                    pasteNext = false;
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    var start = i;
                    while (i < body.Length && (char.IsLetterOrDigit(body[i]) || body[i] == '_')) i++;
                    var name = body.Substring(start, i - start);
                    string value;
                    if (map.TryGetValue(name, out value))
                    {
                        var k = i;
                        while (k < body.Length && char.IsWhiteSpace(body[k])) k++;
                        var pasteAfter = k + 1 < body.Length && body[k] == '#' && body[k + 1] == '#';
                        sb.Append(pasteNext || pasteAfter ? value : Expand(value, macros, active, depth + 1));
                    }
                    else sb.Append(name);
                    pasteNext = false;
                }
                else
                {
                    sb.Append(c);
                    i++;
                    if (!char.IsWhiteSpace(c)) pasteNext = false;
                }
            }
            return sb.ToString();
        }

        // ---- #if expressions and numeric annotations -----------------------------------------------------------

        private static bool EvalCondition(string expression, Dictionary<string, ShaderMacro> macros)
        {
            try
            {
                var withDefined = DefinedOp.Replace(expression, m =>
                    macros.ContainsKey(m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["b"].Value) ? "1" : "0");
                var expanded = Expand(withDefined, macros, new HashSet<string>(StringComparer.Ordinal), 0);
                var value = new ExprParser(expanded, true).Parse();
                return value.HasValue ? Math.Abs(value.Value) > 1e-12 : true;
            }
            catch { return true; } // cannot tell: keep the code
        }

        /// <summary>A number annotation (ui_min = 0.0; ui_max = 2 * PI; ...). Null when it is not a plain number or simple arithmetic.</summary>
        private static double? Number(string raw, Dictionary<string, ShaderMacro> macros)
        {
            try
            {
                var expanded = Expand(raw, macros, new HashSet<string>(StringComparer.Ordinal), 0);
                return new ExprParser(expanded, false).Parse();
            }
            catch { return null; }
        }

        /// <summary>Tiny evaluator for #if lines and number annotations: + - * / % comparisons, ! && ||, ?:, parentheses, hex numbers.</summary>
        private sealed class ExprParser
        {
            private readonly string s;
            private readonly bool unknownIsZero;
            private int pos;
            private bool failed;

            public ExprParser(string text, bool unknownIsZero) { s = text ?? string.Empty; this.unknownIsZero = unknownIsZero; }

            public double? Parse()
            {
                var v = Ternary();
                SkipWs();
                if (failed || pos < s.Length) return null;
                return v;
            }

            private void SkipWs() { while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++; }

            private bool Eat(string op)
            {
                SkipWs();
                if (string.CompareOrdinal(s, pos, op, 0, op.Length) != 0) return false;
                pos += op.Length;
                return true;
            }

            private bool Peek(string op)
            {
                SkipWs();
                return string.CompareOrdinal(s, pos, op, 0, op.Length) == 0;
            }

            private double Ternary()
            {
                var c = Or();
                if (Peek("?"))
                {
                    Eat("?");
                    var a = Ternary();
                    if (!Eat(":")) { failed = true; return 0; }
                    var b = Ternary();
                    return Math.Abs(c) > 1e-12 ? a : b;
                }
                return c;
            }

            private double Or()
            {
                var l = And();
                while (Peek("||")) { Eat("||"); var r = And(); l = (Math.Abs(l) > 1e-12 || Math.Abs(r) > 1e-12) ? 1 : 0; }
                return l;
            }

            private double And()
            {
                var l = Equality();
                while (Peek("&&")) { Eat("&&"); var r = Equality(); l = (Math.Abs(l) > 1e-12 && Math.Abs(r) > 1e-12) ? 1 : 0; }
                return l;
            }

            private double Equality()
            {
                var l = Relational();
                while (true)
                {
                    if (Peek("==")) { Eat("=="); l = Math.Abs(l - Relational()) < 1e-12 ? 1 : 0; }
                    else if (Peek("!=")) { Eat("!="); l = Math.Abs(l - Relational()) >= 1e-12 ? 1 : 0; }
                    else return l;
                }
            }

            private double Relational()
            {
                var l = Additive();
                while (true)
                {
                    if (Peek("<=")) { Eat("<="); l = l <= Additive() ? 1 : 0; }
                    else if (Peek(">=")) { Eat(">="); l = l >= Additive() ? 1 : 0; }
                    else if (Peek("<") && !Peek("<<")) { Eat("<"); l = l < Additive() ? 1 : 0; }
                    else if (Peek(">") && !Peek(">>")) { Eat(">"); l = l > Additive() ? 1 : 0; }
                    else return l;
                }
            }

            private double Additive()
            {
                var l = Multiplicative();
                while (true)
                {
                    if (Peek("+")) { Eat("+"); l += Multiplicative(); }
                    else if (Peek("-")) { Eat("-"); l -= Multiplicative(); }
                    else return l;
                }
            }

            private double Multiplicative()
            {
                var l = Unary();
                while (true)
                {
                    if (Peek("*")) { Eat("*"); l *= Unary(); }
                    else if (Peek("/")) { Eat("/"); var r = Unary(); if (Math.Abs(r) < 1e-12) { failed = true; return 0; } l /= r; }
                    else if (Peek("%")) { Eat("%"); var r = Unary(); if (Math.Abs(r) < 1e-12) { failed = true; return 0; } l %= r; }
                    else return l;
                }
            }

            private double Unary()
            {
                if (Peek("!") && !Peek("!=")) { Eat("!"); return Math.Abs(Unary()) > 1e-12 ? 0 : 1; }
                if (Peek("-")) { Eat("-"); return -Unary(); }
                if (Peek("+")) { Eat("+"); return Unary(); }
                return Primary();
            }

            private double Primary()
            {
                SkipWs();
                if (pos >= s.Length) { failed = true; return 0; }

                if (s[pos] == '(')
                {
                    pos++;
                    var v = Ternary();
                    if (!Eat(")")) failed = true;
                    return v;
                }

                var start = pos;
                if (char.IsDigit(s[pos]) || s[pos] == '.')
                {
                    if (s[pos] == '0' && pos + 1 < s.Length && (s[pos + 1] == 'x' || s[pos + 1] == 'X'))
                    {
                        pos += 2;
                        var hexStart = pos;
                        while (pos < s.Length && Uri.IsHexDigit(s[pos])) pos++;
                        long hex;
                        if (long.TryParse(s.Substring(hexStart, pos - hexStart), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hex))
                        {
                            while (pos < s.Length && "uUlL".IndexOf(s[pos]) >= 0) pos++;
                            return hex;
                        }
                        failed = true;
                        return 0;
                    }

                    while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.')) pos++;
                    if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
                    {
                        var save = pos;
                        pos++;
                        if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                        if (pos < s.Length && char.IsDigit(s[pos])) { while (pos < s.Length && char.IsDigit(s[pos])) pos++; }
                        else pos = save;
                    }
                    double d;
                    if (!double.TryParse(s.Substring(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { failed = true; return 0; }
                    while (pos < s.Length && "fFuUlL".IndexOf(s[pos]) >= 0) pos++;
                    return d;
                }

                if (char.IsLetter(s[pos]) || s[pos] == '_')
                {
                    while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] == '_')) pos++;
                    var word = s.Substring(start, pos - start);
                    if (word == "true") return 1;
                    if (word == "false") return 0;
                    if (unknownIsZero) return 0;
                }

                failed = true;
                return 0;
            }
        }

        private static readonly Regex Include = new Regex("^[ \\t]*#\\s*include\\s+\"([^\"]+)\"[^\\r\\n]*", RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>
        /// The effect's source with its #include "..." files pasted in (settings are often declared in an include).
        /// An include is looked up next to the including file, then in the given folders, then by bare file name in
        /// <paramref name="includeIndex"/>. Unresolvable includes are left out.
        /// </summary>
        public static string ReadWithIncludes(string path, IList<string> includeDirs, IDictionary<string, string> includeIndex)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return Expand(path, includeDirs ?? new List<string>(), includeIndex, seen, 0);
        }

        private static string Expand(string path, IList<string> dirs, IDictionary<string, string> index, HashSet<string> seen, int depth)
        {
            string full;
            try { full = System.IO.Path.GetFullPath(path); } catch { return string.Empty; }
            if (depth > 6 || !seen.Add(full)) return string.Empty;

            string text;
            try { text = System.IO.File.ReadAllText(full); } catch { return string.Empty; }
            var folder = System.IO.Path.GetDirectoryName(full);

            return Include.Replace(text, m =>
            {
                var name = m.Groups[1].Value.Replace('/', System.IO.Path.DirectorySeparatorChar);
                string found = null;
                try
                {
                    var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, name));
                    if (System.IO.File.Exists(candidate)) found = candidate;
                    if (found == null)
                        foreach (var dir in dirs)
                        {
                            var c = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, name));
                            if (System.IO.File.Exists(c)) { found = c; break; }
                        }
                    if (found == null && index != null)
                    {
                        string indexed;
                        if (index.TryGetValue(System.IO.Path.GetFileName(name), out indexed)) found = indexed;
                    }
                }
                catch { }
                return found == null ? string.Empty : "\n" + Expand(found, dirs, index, seen, depth + 1) + "\n";
            });
        }

        private static readonly Regex StringLiterals = new Regex("^\\s*(?:\"(?:[^\"\\\\]|\\\\.)*\"\\s*)+$", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex OneLiteral = new Regex("\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// The text of an annotation value: macros expanded, adjacent string literals joined ("a" "b" → ab).
        /// Null when what is left is not a string (a macro that could not be resolved), so a macro's name is never shown as if it were text.
        /// </summary>
        private static string Text(string raw, Dictionary<string, ShaderMacro> macros, bool keepLineBreaks)
        {
            if (raw == null) return null;
            var value = SafeExpand(raw, macros);
            if (!StringLiterals.IsMatch(value)) return null;

            var sb = new StringBuilder();
            foreach (Match m in OneLiteral.Matches(value)) sb.Append(m.Groups[1].Value);
            return sb.ToString()
                .Replace("\\\"", "\"")
                .Replace("\\n", keepLineBreaks ? "\n" : " ");
        }

        /// <summary>"float3(1.0, 0.5, 0.0)" → "1,0.5,0"; "true" → "1"; plain numbers stay numbers (the way a preset stores them).</summary>
        private static string CleanDefault(string def)
        {
            if (string.IsNullOrWhiteSpace(def)) return null;
            var d = def.Trim();
            if (d == "true") return "1";
            if (d == "false") return "0";

            var open = d.IndexOf('(');
            if (open > 0 && d.EndsWith(")", StringComparison.Ordinal))
                d = d.Substring(open + 1, d.Length - open - 2);
            var parts = d.Split(',').Select(p => p.Trim().TrimEnd('f', 'F')).ToList();
            return string.Join(",", parts);
        }
    }
}
