using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace CoreAI.RuntimeUi
{
    /// <summary>
    /// A forgiving UXML reader. It tolerates what hand- and AI-written markup gets wrong (missing
    /// namespace declarations, unquoted attributes, unclosed or mismatched tags, text content) and never
    /// throws: everything it could not build as written is reported with its line, an unknown element
    /// becomes a labelled placeholder, and the rest of the tree is still built.
    /// </summary>
    public static class UxmlParser
    {
        private const string StructuralUxml = "UXML";
        private const string StructuralTemplate = "Template";
        private const string StructuralInstance = "Instance";
        private const string StructuralOverrides = "AttributeOverrides";
        private const string StructuralStyle = "Style";

        /// <summary>Parses UXML text.</summary>
        public static UxmlDocument Parse(string text, UxmlParseOptions options = null)
        {
            ParseContext context = new(options: options);
            return ParseDocument(text: text, context: context, templateName: null);
        }

        private static UxmlDocument ParseDocument(string text, ParseContext context, string templateName)
        {
            string source = text ?? string.Empty;
            UxmlNode root = new(kind: RuntimeUiElementKind.VisualElement, elementType: StructuralUxml,
                qualifiedName: StructuralUxml, line: 1, column: 1);
            Dictionary<string, string> templates = new(comparer: StringComparer.Ordinal);
            int countBefore = context.ElementCount;
            if (source.Length > context.Limits.MaxTextLength)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlLimitExceeded,
                    severity: RuntimeUiDiagnosticSeverity.Error, line: 1, column: 1,
                    message: "the markup is " + source.Length + " characters; the limit is " +
                             context.Limits.MaxTextLength,
                    templateName: templateName);
                return new UxmlDocument(root: root, diagnostics: context.Diagnostics.ToArray(), templates: templates,
                    elementCount: 0);
            }

            RawElement rawRoot = Tokenize(text: source, context: context, templateName: templateName);
            DocumentState state = new(templates: templates, templateName: templateName);
            ConvertChildren(raw: rawRoot, parent: root, scope: NamespaceScope.Empty, depth: 1, context: context,
                state: state, topLevel: true);
            return new UxmlDocument(root: root, diagnostics: context.Diagnostics.ToArray(), templates: templates,
                elementCount: context.ElementCount - countBefore);
        }

        private static RawElement Tokenize(string text, ParseContext context, string templateName)
        {
            RuntimeUiLineMap lines = new(text: text);
            RawElement root = new(name: null, line: 1, column: 1);
            List<RawElement> stack = new() { root };
            int pos = 0;
            while (pos < text.Length)
            {
                int lt = text.IndexOf(value: '<', startIndex: pos);
                if (lt < 0)
                {
                    AddText(parent: stack[index: stack.Count - 1], text: text, start: pos, end: text.Length,
                        lines: lines, context: context, templateName: templateName, decode: true);
                    break;
                }

                if (lt > pos)
                    AddText(parent: stack[index: stack.Count - 1], text: text, start: pos, end: lt, lines: lines,
                        context: context, templateName: templateName, decode: true);

                if (StartsWith(text: text, index: lt, value: "<!--"))
                {
                    int end = text.IndexOf(value: "-->", startIndex: lt + 4, comparisonType: StringComparison.Ordinal);
                    if (end < 0)
                    {
                        Report(context: context, lines: lines, offset: lt, code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                            severity: RuntimeUiDiagnosticSeverity.Error, message: "a comment is never closed",
                            templateName: templateName);
                        pos = text.Length;
                    }
                    else
                    {
                        pos = end + 3;
                    }

                    continue;
                }

                if (StartsWith(text: text, index: lt, value: "<![CDATA["))
                {
                    int end = text.IndexOf(value: "]]>", startIndex: lt + 9, comparisonType: StringComparison.Ordinal);
                    int stop = end < 0 ? text.Length : end;
                    if (end < 0)
                        Report(context: context, lines: lines, offset: lt, code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                            severity: RuntimeUiDiagnosticSeverity.Error, message: "a CDATA section is never closed",
                            templateName: templateName);

                    AddText(parent: stack[index: stack.Count - 1], text: text, start: lt + 9, end: stop, lines: lines,
                        context: context, templateName: templateName, decode: false);
                    pos = end < 0 ? text.Length : end + 3;
                    continue;
                }

                if (StartsWith(text: text, index: lt, value: "<?") || StartsWith(text: text, index: lt, value: "<!"))
                {
                    string terminator = text[index: lt + 1] == '?' ? "?>" : ">";
                    int end = text.IndexOf(value: terminator, startIndex: lt + 2,
                        comparisonType: StringComparison.Ordinal);
                    if (end < 0)
                    {
                        Report(context: context, lines: lines, offset: lt, code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                            severity: RuntimeUiDiagnosticSeverity.Error, message: "a declaration is never closed",
                            templateName: templateName);
                        pos = text.Length;
                    }
                    else
                    {
                        pos = end + terminator.Length;
                    }

                    continue;
                }

                if (StartsWith(text: text, index: lt, value: "</"))
                {
                    pos = ReadCloseTag(text: text, lt: lt, lines: lines, stack: stack, context: context,
                        templateName: templateName);
                    continue;
                }

                if (lt + 1 < text.Length && IsNameStart(c: text[index: lt + 1]))
                {
                    pos = ReadStartTag(text: text, lt: lt, lines: lines, stack: stack, context: context,
                        templateName: templateName);
                    continue;
                }

                Report(context: context, lines: lines, offset: lt, code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Error,
                    message: "'<' does not start a tag; write &lt; for a literal '<'", templateName: templateName);
                AddText(parent: stack[index: stack.Count - 1], text: text, start: lt, end: lt + 1, lines: lines,
                    context: context, templateName: templateName, decode: false);
                pos = lt + 1;
            }

            for (int i = stack.Count - 1; i >= 1; i--)
            {
                RawElement open = stack[index: i];
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlUnclosedElement,
                    severity: RuntimeUiDiagnosticSeverity.Error,
                    line: open.Line, column: open.Column, message: "<" + open.Name + "> is never closed",
                    templateName: templateName);
            }

            return root;
        }

        private static int ReadStartTag(string text, int lt, RuntimeUiLineMap lines, List<RawElement> stack,
            ParseContext context, string templateName)
        {
            int pos = lt + 1;
            string name = ReadName(text: text, pos: ref pos);
            lines.Locate(offset: lt, line: out int line, column: out int column);
            RawElement element = new(name: name, line: line, column: column);
            bool selfClosing = false;
            bool closed = false;
            while (pos < text.Length)
            {
                char c = text[index: pos];
                if (char.IsWhiteSpace(c: c))
                {
                    pos++;
                    continue;
                }

                if (c == '/' && pos + 1 < text.Length && text[index: pos + 1] == '>')
                {
                    selfClosing = true;
                    closed = true;
                    pos += 2;
                    break;
                }

                if (c == '>')
                {
                    closed = true;
                    pos++;
                    break;
                }

                if (c == '<') break;

                if (!IsNameStart(c: c))
                {
                    Report(context: context, lines: lines, offset: pos, code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        message: "unexpected '" + c + "' in <" + name + ">", templateName: templateName);
                    pos++;
                    continue;
                }

                int attributeStart = pos;
                string attributeName = ReadName(text: text, pos: ref pos);
                lines.Locate(offset: attributeStart, line: out int attributeLine, column: out int attributeColumn);
                while (pos < text.Length && char.IsWhiteSpace(c: text[index: pos])) pos++;

                string value = string.Empty;
                if (pos < text.Length && text[index: pos] == '=')
                {
                    pos++;
                    while (pos < text.Length && char.IsWhiteSpace(c: text[index: pos])) pos++;

                    if (pos < text.Length && (text[index: pos] == '"' || text[index: pos] == '\''))
                    {
                        char quote = text[index: pos];
                        int end = text.IndexOf(value: quote, startIndex: pos + 1);
                        if (end < 0)
                        {
                            Report(context: context, lines: lines, offset: pos,
                                code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                                severity: RuntimeUiDiagnosticSeverity.Error,
                                message: "the value of '" + attributeName + "' is never closed",
                                templateName: templateName);
                            int tagEnd = text.IndexOf(value: '>', startIndex: pos + 1);
                            end = tagEnd < 0 ? text.Length : tagEnd;
                            value = DecodeEntities(text: text.Substring(startIndex: pos + 1, length: end - pos - 1),
                                context: context, line: attributeLine,
                                column: attributeColumn, templateName: templateName);
                            pos = end;
                        }
                        else
                        {
                            value = DecodeEntities(text: text.Substring(startIndex: pos + 1, length: end - pos - 1),
                                context: context, line: attributeLine,
                                column: attributeColumn, templateName: templateName);
                            pos = end + 1;
                        }
                    }
                    else
                    {
                        int start = pos;
                        while (pos < text.Length && !char.IsWhiteSpace(c: text[index: pos]) && text[index: pos] != '>'
                               && !(text[index: pos] == '/' && pos + 1 < text.Length && text[index: pos + 1] == '>'))
                            pos++;

                        value = DecodeEntities(text: text.Substring(startIndex: start, length: pos - start),
                            context: context, line: attributeLine,
                            column: attributeColumn, templateName: templateName);
                        context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                            severity: RuntimeUiDiagnosticSeverity.Warning,
                            line: attributeLine, column: attributeColumn,
                            message: "the value of '" + attributeName + "' is not quoted; it was read as '" + value +
                                     "'",
                            templateName: templateName);
                    }
                }
                else
                {
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Warning,
                        line: attributeLine, column: attributeColumn, message: "'" + attributeName + "' has no value",
                        templateName: templateName);
                }

                if (element.HasAttribute(name: attributeName))
                {
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Warning,
                        line: attributeLine, column: attributeColumn,
                        message: "'" + attributeName + "' is set twice on <" + name + ">; the first value is kept",
                        templateName: templateName);
                    continue;
                }

                element.Attributes.Add(item: new UxmlAttribute(name: attributeName, value: value, line: attributeLine,
                    column: attributeColumn));
            }

            if (!closed)
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Error, line: line, column: column,
                    message: "the tag <" + name + " is never closed with '>'", templateName: templateName);

            RawElement parent = stack[index: stack.Count - 1];
            parent.Children.Add(item: element);
            if (!selfClosing && closed)
            {
                if (stack.Count > context.Limits.MaxDepth + 1)
                    context.ReportDepthOnce(line: line, column: column, templateName: templateName);

                stack.Add(item: element);
            }

            return pos;
        }

        private static int ReadCloseTag(string text, int lt, RuntimeUiLineMap lines, List<RawElement> stack,
            ParseContext context, string templateName)
        {
            int pos = lt + 2;
            string name = ReadName(text: text, pos: ref pos);
            int end = text.IndexOf(value: '>', startIndex: pos);
            lines.Locate(offset: lt, line: out int line, column: out int column);
            int next = end < 0 ? text.Length : end + 1;
            if (end < 0)
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Error, line: line, column: column,
                    message: "the closing tag </" + name + " is never closed with '>'", templateName: templateName);

            if (name.Length == 0)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Error, line: line, column: column,
                    message: "a closing tag has no name", templateName: templateName);
                return next;
            }

            for (int i = stack.Count - 1; i >= 1; i--)
            {
                if (!string.Equals(a: stack[index: i].Name, b: name, comparisonType: StringComparison.Ordinal))
                    continue;

                for (int j = stack.Count - 1; j > i; j--)
                {
                    RawElement unclosed = stack[index: j];
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlUnclosedElement,
                        severity: RuntimeUiDiagnosticSeverity.Error,
                        line: unclosed.Line, column: unclosed.Column,
                        message: "<" + unclosed.Name + "> is not closed before </" + name + "> on line " + line,
                        templateName: templateName);
                }

                stack.RemoveRange(index: i, count: stack.Count - i);
                return next;
            }

            context.Report(code: RuntimeUiDiagnosticCodes.UxmlMismatchedCloseTag,
                severity: RuntimeUiDiagnosticSeverity.Error, line: line,
                column: column, message: "</" + name + "> closes no open element and was ignored",
                templateName: templateName);
            return next;
        }

        private static void AddText(RawElement parent, string text, int start, int end, RuntimeUiLineMap lines,
            ParseContext context, string templateName, bool decode)
        {
            if (end <= start) return;

            string raw = text.Substring(startIndex: start, length: end - start);
            if (raw.Trim().Length == 0) return;

            lines.Locate(offset: start + (raw.Length - raw.TrimStart().Length), line: out int line,
                column: out int column);
            string value = decode
                ? DecodeEntities(text: raw, context: context, line: line, column: column, templateName: templateName)
                : raw;
            parent.Children.Add(item: new RawText(text: value, line: line, column: column));
        }

        private static void ConvertChildren(
            RawElement raw,
            UxmlNode parent,
            NamespaceScope scope,
            int depth,
            ParseContext context,
            DocumentState state,
            bool topLevel)
        {
            StringBuilder text = null;
            int textLine = 0;
            int textColumn = 0;
            for (int i = 0; i < raw.Children.Count; i++)
            {
                object child = raw.Children[index: i];
                if (child is RawText rawText)
                {
                    if (text == null)
                    {
                        text = new StringBuilder();
                        textLine = rawText.Line;
                        textColumn = rawText.Column;
                    }
                    else
                    {
                        text.Append(value: ' ');
                    }

                    text.Append(value: rawText.Text.Trim());
                    continue;
                }

                RawElement element = (RawElement)child;
                if (context.LimitReached) return;

                ConvertElement(raw: element, parent: parent, scope: scope.Extend(attributes: element.Attributes),
                    depth: depth, context: context, state: state, topLevel: topLevel);
            }

            if (text != null && text.Length > 0 && !topLevel)
                ApplyTextContent(node: parent, text: text.ToString(), line: textLine, column: textColumn,
                    context: context, state: state);
            else if (text != null && text.Length > 0)
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlTextContent,
                    severity: RuntimeUiDiagnosticSeverity.Warning, line: textLine,
                    column: textColumn, message: "text outside any element was ignored",
                    templateName: state.TemplateName);
        }

        private static void ConvertElement(
            RawElement raw,
            UxmlNode parent,
            NamespaceScope scope,
            int depth,
            ParseContext context,
            DocumentState state,
            bool topLevel)
        {
            ResolveName(qualifiedName: raw.Name, scope: scope, namespaceUri: out string namespaceUri,
                localName: out string localName);
            bool isEngine = namespaceUri == UxmlElementCatalog.EngineNamespace;
            if (isEngine && localName == StructuralUxml)
            {
                if (!topLevel)
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Warning,
                        line: raw.Line, column: raw.Column,
                        message: "a nested <UXML> element was flattened into its parent",
                        templateName: state.TemplateName);

                ConvertChildren(raw: raw, parent: parent, scope: scope, depth: depth, context: context, state: state,
                    topLevel: topLevel);
                return;
            }

            if (isEngine && localName == StructuralTemplate)
            {
                DeclareTemplate(raw: raw, context: context, state: state);
                return;
            }

            if (isEngine && localName == StructuralStyle)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlStyleReferenceIgnored,
                    severity: RuntimeUiDiagnosticSeverity.Info,
                    line: raw.Line, column: raw.Column,
                    message: "<Style> references are not loaded at runtime; pass the USS text to the screen instead",
                    templateName: state.TemplateName);
                return;
            }

            if (isEngine && localName == StructuralOverrides)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Warning, line: raw.Line,
                    column: raw.Column, message: "<AttributeOverrides> is only valid inside <Instance>",
                    templateName: state.TemplateName);
                return;
            }

            if (depth > context.Limits.MaxDepth)
            {
                context.ReportDepthOnce(line: raw.Line, column: raw.Column, templateName: state.TemplateName);
                return;
            }

            if (!context.TryCountElement(line: raw.Line, column: raw.Column, templateName: state.TemplateName)) return;

            if (isEngine && localName == StructuralInstance)
            {
                ConvertInstance(raw: raw, parent: parent, scope: scope, depth: depth, context: context, state: state);
                return;
            }

            UxmlNode node;
            if (isEngine && UxmlElementCatalog.TryGetKind(typeName: localName, kind: out RuntimeUiElementKind kind))
            {
                node = new UxmlNode(kind: kind, elementType: localName, qualifiedName: raw.Name, line: raw.Line,
                    column: raw.Column);
            }
            else
            {
                node = new UxmlNode(kind: RuntimeUiElementKind.Placeholder, elementType: localName,
                    qualifiedName: raw.Name, line: raw.Line, column: raw.Column);
                ReportUnknownElement(raw: raw, namespaceUri: namespaceUri, localName: localName, node: node,
                    context: context, state: state);
            }

            ApplyAttributes(node: node, attributes: raw.Attributes, context: context, state: state);
            parent.AddChild(child: node);
            ConvertChildren(raw: raw, parent: node, scope: scope, depth: depth + 1, context: context, state: state,
                topLevel: false);
            if (node.Kind == RuntimeUiElementKind.ListView)
                ResolveItemTemplate(listView: node, context: context, state: state);
        }

        private static void ReportUnknownElement(RawElement raw, string namespaceUri, string localName, UxmlNode node,
            ParseContext context, DocumentState state)
        {
            string reason;
            string code = RuntimeUiDiagnosticCodes.UxmlUnknownElement;
            if (namespaceUri == UxmlElementCatalog.EditorNamespace)
            {
                code = RuntimeUiDiagnosticCodes.UxmlEditorOnlyElement;
                reason = "<" + raw.Name + "> is an editor-only element and does not exist in a player";
            }
            else if (namespaceUri == UxmlElementCatalog.EngineNamespace &&
                     UxmlElementCatalog.IsKnownUnbuilt(typeName: localName))
            {
                reason = "<" + raw.Name + "> is a UI Toolkit element this runtime interpreter does not build";
            }
            else if (namespaceUri == UxmlElementCatalog.EngineNamespace)
            {
                reason = "<" + raw.Name + "> is not a UI Toolkit element";
            }
            else
            {
                reason = "<" + raw.Name + "> is a custom element type from '" + namespaceUri +
                         "'; custom types are not available to runtime screens";
            }

            node.PlaceholderReason = reason;
            context.Report(code: code, severity: RuntimeUiDiagnosticSeverity.Warning, line: raw.Line,
                column: raw.Column,
                message: reason + "; a placeholder stands in (supported: " +
                         string.Join(separator: ", ", values: UxmlElementCatalog.SupportedTypeNames) + ")",
                templateName: state.TemplateName);
        }

        private static void ApplyAttributes(UxmlNode node, List<UxmlAttribute> attributes, ParseContext context,
            DocumentState state)
        {
            for (int i = 0; i < attributes.Count; i++)
                ApplyAttribute(node: node, attribute: attributes[index: i], context: context,
                    templateName: state.TemplateName, isOverride: false);
        }

        private static void ApplyAttribute(UxmlNode node, UxmlAttribute attribute, ParseContext context,
            string templateName, bool isOverride)
        {
            string name = attribute.Name;
            if (name == "xmlns" || name.StartsWith(value: "xmlns:", comparisonType: StringComparison.Ordinal)
                                || name.StartsWith(value: "xsi:", comparisonType: StringComparison.Ordinal)
                                || name == "editor-extension-mode")
                return;

            if (name == "name")
            {
                if (isOverride)
                {
                    ReportUnsupportedOverride(attribute: attribute, context: context, templateName: templateName);
                    return;
                }

                node.Name = attribute.Value.Trim().Length == 0 ? null : attribute.Value.Trim();
                return;
            }

            if (name == "class")
            {
                if (isOverride)
                {
                    ReportUnsupportedOverride(attribute: attribute, context: context, templateName: templateName);
                    return;
                }

                string[] classes = attribute.Value.Split(separator: (char[])null,
                    options: StringSplitOptions.RemoveEmptyEntries);
                for (int c = 0; c < classes.Length; c++) node.AddClass(className: classes[c]);

                return;
            }

            if (name == "style")
            {
                if (isOverride)
                {
                    ReportUnsupportedOverride(attribute: attribute, context: context, templateName: templateName);
                    return;
                }

                RuntimeUiDiagnosticList styleReports = new(capacity: context.Limits.MaxDiagnostics);
                node.InlineStyle = UssParser.ParseInlineDeclarations(text: attribute.Value, baseLine: attribute.Line,
                    source: RuntimeUiSource.InlineStyle, diagnostics: styleReports);
                for (int r = 0; r < styleReports.Count; r++)
                {
                    RuntimeUiDiagnostic report = styleReports.Items[index: r];
                    context.Report(code: report.Code, severity: report.Severity, line: report.Line,
                        column: attribute.Column, message: report.Message,
                        templateName: templateName, source: RuntimeUiSource.InlineStyle);
                }

                return;
            }

            if (node.IsPlaceholder) return;

            if (!UxmlElementCatalog.TryGetAttribute(kind: node.Kind, attributeName: name,
                    spec: out UxmlAttributeSpec spec))
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlUnsupportedAttribute,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    line: attribute.Line, column: attribute.Column,
                    message: "'" + name + "' is not applied to <" + node.ElementType + "> by the runtime interpreter",
                    templateName: templateName);
                return;
            }

            if (!spec.TryNormalize(value: attribute.Value, normalized: out string normalized, error: out string error))
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlInvalidAttributeValue,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    line: attribute.Line, column: attribute.Column,
                    message: "'" + name + "' on <" + node.ElementType + ">: " + error,
                    templateName: templateName);
                return;
            }

            node.SetAttribute(attribute: new UxmlAttribute(name: name, value: normalized, line: attribute.Line,
                column: attribute.Column));
        }

        private static void ReportUnsupportedOverride(UxmlAttribute attribute, ParseContext context,
            string templateName)
        {
            context.Report(code: RuntimeUiDiagnosticCodes.UxmlUnsupportedAttribute,
                severity: RuntimeUiDiagnosticSeverity.Warning,
                line: attribute.Line, column: attribute.Column,
                message: "'" + attribute.Name + "' cannot be overridden by <AttributeOverrides>",
                templateName: templateName);
        }

        private static void ApplyTextContent(UxmlNode node, string text, int line, int column, ParseContext context,
            DocumentState state)
        {
            bool takesText = node.Kind == RuntimeUiElementKind.Label || node.Kind == RuntimeUiElementKind.Button;
            if (takesText && node.GetAttribute(name: "text") == null)
            {
                node.SetAttribute(attribute: new UxmlAttribute(name: "text", value: text, line: line, column: column));
                node.Text = text;
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlTextContent,
                    severity: RuntimeUiDiagnosticSeverity.Info, line: line, column: column,
                    message: "the text content of <" + node.ElementType +
                             "> was used as its text; the editor importer " +
                             "only reads the text attribute", templateName: state.TemplateName);
                return;
            }

            node.Text = text;
            context.Report(code: RuntimeUiDiagnosticCodes.UxmlTextContent,
                severity: RuntimeUiDiagnosticSeverity.Warning, line: line, column: column,
                message: "text content of <" + node.ElementType + "> was ignored; use the text attribute",
                templateName: state.TemplateName);
        }

        private static void DeclareTemplate(RawElement raw, ParseContext context, DocumentState state)
        {
            string alias = raw.GetAttribute(name: "name");
            string src = raw.GetAttribute(name: "src") ?? raw.GetAttribute(name: "path");
            if (string.IsNullOrWhiteSpace(value: alias)) alias = src;

            if (string.IsNullOrWhiteSpace(value: alias))
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Warning, line: raw.Line,
                    column: raw.Column, message: "<Template> needs a name or a src", templateName: state.TemplateName);
                return;
            }

            state.Templates[key: alias.Trim()] = string.IsNullOrWhiteSpace(value: src) ? alias.Trim() : src.Trim();
        }

        private static void ConvertInstance(RawElement raw, UxmlNode parent, NamespaceScope scope, int depth,
            ParseContext context, DocumentState state)
        {
            UxmlNode container = new(kind: RuntimeUiElementKind.TemplateContainer, elementType: "TemplateContainer",
                qualifiedName: raw.Name, line: raw.Line,
                column: raw.Column);
            List<UxmlAttribute> attributes = new();
            for (int i = 0; i < raw.Attributes.Count; i++)
                if (raw.Attributes[index: i].Name != "template")
                    attributes.Add(item: raw.Attributes[index: i]);

            string alias = raw.GetAttribute(name: "template");
            container.TemplateName = alias;
            ApplyAttributes(node: container, attributes: attributes, context: context, state: state);
            parent.AddChild(child: container);
            if (string.IsNullOrWhiteSpace(value: alias))
            {
                MakeMissingTemplatePlaceholder(container: container, reason: "<Instance> has no template attribute",
                    raw: raw, context: context, state: state);
                return;
            }

            UxmlNode templateRoot = LoadTemplate(alias: alias.Trim(), line: raw.Line, column: raw.Column,
                context: context, state: state);
            if (templateRoot == null) return;

            for (int i = 0; i < templateRoot.Children.Count; i++)
            {
                if (!context.TryCountElements(count: templateRoot.Children[index: i].CountDescendantsAndSelf(),
                        line: raw.Line, column: raw.Column,
                        templateName: state.TemplateName))
                    break;

                container.AddChild(child: templateRoot.Children[index: i].DeepClone());
            }

            for (int i = 0; i < raw.Children.Count; i++)
            {
                if (raw.Children[index: i] is not RawElement child) continue;

                ResolveName(qualifiedName: child.Name, scope: scope.Extend(attributes: child.Attributes),
                    namespaceUri: out string ns, localName: out string local);
                if (ns == UxmlElementCatalog.EngineNamespace && local == StructuralOverrides)
                    ApplyOverrides(container: container, overrides: child, context: context, state: state);
                else
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Warning,
                        line: child.Line, column: child.Column,
                        message: "<" + child.Name +
                                 "> inside <Instance> was ignored; only <AttributeOverrides> is allowed",
                        templateName: state.TemplateName);
            }
        }

        private static void ApplyOverrides(UxmlNode container, RawElement overrides, ParseContext context,
            DocumentState state)
        {
            string target = overrides.GetAttribute(name: "element-name");
            if (string.IsNullOrWhiteSpace(value: target))
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    line: overrides.Line, column: overrides.Column,
                    message: "<AttributeOverrides> needs an element-name", templateName: state.TemplateName);
                return;
            }

            List<UxmlNode> matches = new();
            CollectByName(node: container, name: target.Trim(), output: matches);
            if (matches.Count == 0)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                    severity: RuntimeUiDiagnosticSeverity.Warning,
                    line: overrides.Line, column: overrides.Column,
                    message: "<AttributeOverrides> names '" + target + "', which the template does not contain",
                    templateName: state.TemplateName);
                return;
            }

            for (int i = 0; i < overrides.Attributes.Count; i++)
            {
                UxmlAttribute attribute = overrides.Attributes[index: i];
                if (attribute.Name == "element-name") continue;

                for (int m = 0; m < matches.Count; m++)
                    ApplyAttribute(node: matches[index: m], attribute: attribute, context: context,
                        templateName: state.TemplateName, isOverride: true);
            }
        }

        private static void CollectByName(UxmlNode node, string name, List<UxmlNode> output)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                UxmlNode child = node.Children[index: i];
                if (child.Name == name) output.Add(item: child);

                CollectByName(node: child, name: name, output: output);
            }
        }

        private static void ResolveItemTemplate(UxmlNode listView, ParseContext context, DocumentState state)
        {
            string alias = listView.GetAttribute(name: "item-template");
            if (string.IsNullOrWhiteSpace(value: alias)) return;

            UxmlNode templateRoot = LoadTemplate(alias: alias.Trim(), line: listView.Line, column: listView.Column,
                context: context, state: state);
            if (templateRoot == null) return;

            UxmlNode item = new(kind: RuntimeUiElementKind.TemplateContainer, elementType: "TemplateContainer",
                qualifiedName: "TemplateContainer",
                line: listView.Line, column: listView.Column) { TemplateName = alias.Trim() };
            for (int i = 0; i < templateRoot.Children.Count; i++)
                item.AddChild(child: templateRoot.Children[index: i].DeepClone());

            listView.ItemTemplate = item;
        }

        private static UxmlNode LoadTemplate(string alias, int line, int column, ParseContext context,
            DocumentState state)
        {
            string reference = state.Templates.TryGetValue(key: alias, value: out string src) ? src : alias;
            if (context.TemplateCache.TryGetValue(key: reference, value: out UxmlNode cached)) return cached;

            if (context.TemplateStack.Contains(item: reference) ||
                context.TemplateStack.Count >= context.Limits.MaxTemplateDepth)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlTemplateRecursion,
                    severity: RuntimeUiDiagnosticSeverity.Error, line: line,
                    column: column,
                    message: "the template '" + alias + "' instantiates itself or nests deeper than " +
                             context.Limits.MaxTemplateDepth + " levels", templateName: state.TemplateName);
                return null;
            }

            IUxmlTemplateResolver resolver = context.Resolver;
            string text = null;
            bool found = resolver != null
                         && (resolver.TryResolve(reference: reference, uxmlText: out text)
                             || (!string.Equals(a: reference, b: alias, comparisonType: StringComparison.Ordinal)
                                 && resolver.TryResolve(reference: alias, uxmlText: out text)));
            if (!found)
            {
                context.Report(code: RuntimeUiDiagnosticCodes.UxmlTemplateNotFound,
                    severity: RuntimeUiDiagnosticSeverity.Warning, line: line,
                    column: column,
                    message: "the template '" + alias + "' (" + reference +
                             ") is not registered with the runtime UI host",
                    templateName: state.TemplateName);
                return null;
            }

            context.TemplateStack.Add(item: reference);
            int countBefore = context.ElementCount;
            UxmlDocument document = ParseDocument(text: text, context: context, templateName: alias);
            context.TemplateStack.RemoveAt(index: context.TemplateStack.Count - 1);

            // WHY: the template's own parse counted its elements; each instance counts its clones again,
            // so the definition must not use up the budget a second time.
            context.RewindElementCount(count: countBefore);
            context.TemplateCache[key: reference] = document.Root;
            return document.Root;
        }

        private static void MakeMissingTemplatePlaceholder(UxmlNode container, string reason, RawElement raw,
            ParseContext context, DocumentState state)
        {
            container.Kind = RuntimeUiElementKind.Placeholder;
            container.PlaceholderReason = reason;
            context.Report(code: RuntimeUiDiagnosticCodes.UxmlTemplateNotFound,
                severity: RuntimeUiDiagnosticSeverity.Warning,
                line: raw.Line, column: raw.Column, message: reason, templateName: state.TemplateName);
        }

        private static void ResolveName(string qualifiedName, NamespaceScope scope, out string namespaceUri,
            out string localName)
        {
            string name = qualifiedName ?? string.Empty;
            int colon = name.IndexOf(value: ':');
            string prefix = colon > 0 ? name.Substring(startIndex: 0, length: colon) : string.Empty;
            string local = colon > 0 ? name.Substring(startIndex: colon + 1) : name;
            int dot = local.LastIndexOf(value: '.');
            if (dot > 0)
            {
                namespaceUri = local.Substring(startIndex: 0, length: dot);
                localName = local.Substring(startIndex: dot + 1);
                return;
            }

            localName = local;
            string declared = scope.Lookup(prefix: prefix);
            if (declared != null)
            {
                namespaceUri = declared;
                return;
            }

            // WHY: hand- and AI-written UXML routinely uses ui:/engine: without declaring them, or no
            // prefix at all; refusing those would turn every such screen into placeholders.
            switch (prefix)
            {
                case "":
                case "ui":
                case "engine":
                    namespaceUri = UxmlElementCatalog.EngineNamespace;
                    break;
                case "uie":
                case "editor":
                    namespaceUri = UxmlElementCatalog.EditorNamespace;
                    break;
                default:
                    namespaceUri = prefix;
                    break;
            }
        }

        private static string DecodeEntities(string text, ParseContext context, int line, int column,
            string templateName)
        {
            int amp = text.IndexOf(value: '&');
            if (amp < 0) return text;

            StringBuilder builder = new(capacity: text.Length);
            int pos = 0;
            while (amp >= 0)
            {
                builder.Append(value: text, startIndex: pos, count: amp - pos);
                int semicolon = text.IndexOf(value: ';', startIndex: amp + 1);
                string entity = semicolon > amp && semicolon - amp <= 10
                    ? text.Substring(startIndex: amp + 1, length: semicolon - amp - 1)
                    : null;
                string decoded = entity == null ? null : DecodeEntity(entity: entity);
                if (decoded == null)
                {
                    context.Report(code: RuntimeUiDiagnosticCodes.UxmlMalformed,
                        severity: RuntimeUiDiagnosticSeverity.Warning, line: line,
                        column: column, message: "'&' does not start a known entity; write &amp; for a literal '&'",
                        templateName: templateName);
                    builder.Append(value: '&');
                    pos = amp + 1;
                }
                else
                {
                    builder.Append(value: decoded);
                    pos = semicolon + 1;
                }

                amp = text.IndexOf(value: '&', startIndex: pos);
            }

            builder.Append(value: text, startIndex: pos, count: text.Length - pos);
            return builder.ToString();
        }

        private static string DecodeEntity(string entity)
        {
            switch (entity)
            {
                case "lt": return "<";
                case "gt": return ">";
                case "amp": return "&";
                case "quot": return "\"";
                case "apos": return "'";
            }

            if (entity.Length > 1 && entity[index: 0] == '#')
            {
                bool hex = entity[index: 1] == 'x' || entity[index: 1] == 'X';
                string digits = hex ? entity.Substring(startIndex: 2) : entity.Substring(startIndex: 1);
                if (int.TryParse(s: digits, style: hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                        provider: CultureInfo.InvariantCulture, result: out int code) && code > 0 && code <= 0x10FFFF
                    && (code < 0xD800 || code > 0xDFFF))
                    return char.ConvertFromUtf32(utf32: code);
            }

            return null;
        }

        private static void Report(ParseContext context, RuntimeUiLineMap lines, int offset, string code,
            RuntimeUiDiagnosticSeverity severity, string message, string templateName)
        {
            lines.Locate(offset: offset, line: out int line, column: out int column);
            context.Report(code: code, severity: severity, line: line, column: column, message: message,
                templateName: templateName);
        }

        private static bool StartsWith(string text, int index, string value)
        {
            return string.CompareOrdinal(strA: text, indexA: index, strB: value, indexB: 0, length: value.Length) == 0;
        }

        private static bool IsNameStart(char c)
        {
            return char.IsLetter(c: c) || c == '_';
        }

        private static string ReadName(string text, ref int pos)
        {
            int start = pos;
            while (pos < text.Length)
            {
                char c = text[index: pos];
                if (char.IsLetterOrDigit(c: c) || c == '_' || c == '-' || c == '.' || c == ':')
                {
                    pos++;
                    continue;
                }

                break;
            }

            return text.Substring(startIndex: start, length: pos - start);
        }

        private sealed class RawElement
        {
            public RawElement(string name, int line, int column)
            {
                Name = name ?? string.Empty;
                Line = line;
                Column = column;
            }

            public string Name { get; }

            public int Line { get; }

            public int Column { get; }

            public List<UxmlAttribute> Attributes { get; } = new();

            public List<object> Children { get; } = new();

            public bool HasAttribute(string name)
            {
                return GetAttribute(name: name) != null;
            }

            public string GetAttribute(string name)
            {
                for (int i = 0; i < Attributes.Count; i++)
                    if (string.Equals(a: Attributes[index: i].Name, b: name, comparisonType: StringComparison.Ordinal))
                        return Attributes[index: i].Value;

                return null;
            }
        }

        private sealed class RawText
        {
            public RawText(string text, int line, int column)
            {
                Text = text;
                Line = line;
                Column = column;
            }

            public string Text { get; }

            public int Line { get; }

            public int Column { get; }
        }

        private sealed class NamespaceScope
        {
            public static readonly NamespaceScope Empty = new(parent: null, prefix: null, uri: null);

            private readonly NamespaceScope _parent;
            private readonly string _prefix;
            private readonly string _uri;

            private NamespaceScope(NamespaceScope parent, string prefix, string uri)
            {
                _parent = parent;
                _prefix = prefix;
                _uri = uri;
            }

            public NamespaceScope Extend(List<UxmlAttribute> attributes)
            {
                NamespaceScope scope = this;
                for (int i = 0; i < attributes.Count; i++)
                {
                    string name = attributes[index: i].Name;
                    if (name == "xmlns")
                        scope = new NamespaceScope(parent: scope, prefix: string.Empty,
                            uri: attributes[index: i].Value.Trim());
                    else if (name.StartsWith(value: "xmlns:", comparisonType: StringComparison.Ordinal))
                        scope = new NamespaceScope(parent: scope, prefix: name.Substring(startIndex: 6),
                            uri: attributes[index: i].Value.Trim());
                }

                return scope;
            }

            public string Lookup(string prefix)
            {
                for (NamespaceScope scope = this; scope != null; scope = scope._parent)
                    if (scope._prefix != null && string.Equals(a: scope._prefix, b: prefix,
                            comparisonType: StringComparison.Ordinal))
                        return scope._uri;

                return null;
            }
        }

        private sealed class DocumentState
        {
            public DocumentState(Dictionary<string, string> templates, string templateName)
            {
                Templates = templates;
                TemplateName = templateName;
            }

            public Dictionary<string, string> Templates { get; }

            public string TemplateName { get; }
        }

        private sealed class ParseContext
        {
            private bool _depthReported;

            public ParseContext(UxmlParseOptions options)
            {
                Limits = options?.Limits ?? RuntimeUiParseLimits.Default;
                Resolver = options?.TemplateResolver;
                Diagnostics = new RuntimeUiDiagnosticList(capacity: Limits.MaxDiagnostics);
            }

            public RuntimeUiParseLimits Limits { get; }

            public IUxmlTemplateResolver Resolver { get; }

            public RuntimeUiDiagnosticList Diagnostics { get; }

            public int ElementCount { get; private set; }

            public bool LimitReached { get; private set; }

            public List<string> TemplateStack { get; } = new();

            public Dictionary<string, UxmlNode> TemplateCache { get; } = new(comparer: StringComparer.Ordinal);

            public void Report(string code, RuntimeUiDiagnosticSeverity severity, int line, int column, string message,
                string templateName, RuntimeUiSource source = RuntimeUiSource.Uxml)
            {
                string text = templateName == null ? message : "in template '" + templateName + "': " + message;
                Diagnostics.Add(code: code, severity: severity, source: source, line: line, column: column,
                    message: text);
            }

            public void ReportDepthOnce(int line, int column, string templateName)
            {
                if (_depthReported) return;

                _depthReported = true;
                Report(code: RuntimeUiDiagnosticCodes.UxmlLimitExceeded, severity: RuntimeUiDiagnosticSeverity.Error,
                    line: line, column: column,
                    message: "elements nest deeper than " + Limits.MaxDepth + " levels; deeper elements were not built",
                    templateName: templateName);
            }

            public void RewindElementCount(int count)
            {
                if (count < ElementCount) ElementCount = count;
            }

            public bool TryCountElement(int line, int column, string templateName)
            {
                return TryCountElements(count: 1, line: line, column: column, templateName: templateName);
            }

            public bool TryCountElements(int count, int line, int column, string templateName)
            {
                if (LimitReached) return false;

                if (ElementCount + count > Limits.MaxElements)
                {
                    LimitReached = true;
                    Report(code: RuntimeUiDiagnosticCodes.UxmlLimitExceeded,
                        severity: RuntimeUiDiagnosticSeverity.Error, line: line, column: column,
                        message: "more than " + Limits.MaxElements + " elements; the rest of the markup was not built",
                        templateName: templateName);
                    return false;
                }

                ElementCount += count;
                return true;
            }
        }
    }
}
