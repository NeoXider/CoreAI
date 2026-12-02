using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Crafting
{
    /// <summary>
    /// Small JSON schema validator used by CoreAI tool contracts.
    /// </summary>
    public sealed class JsonSchemaValidator
    {
        private readonly string _schemaName;
        private readonly List<JsonFieldSchema> _fields = new();

        /// <summary>
        /// Creates a validator with a schema name used in diagnostic messages.
        /// </summary>
        public JsonSchemaValidator(string schemaName)
        {
            _schemaName = schemaName ?? throw new ArgumentNullException(paramName: nameof(schemaName));
        }

        /// <summary>
        /// Adds a field schema to this validator.
        /// </summary>
        public JsonSchemaValidator AddField(JsonFieldSchema field)
        {
            _fields.Add(item: field ?? throw new ArgumentNullException(paramName: nameof(field)));
            return this;
        }

        /// <summary>
        /// Adds a field schema from inline field constraints.
        /// </summary>
        public JsonSchemaValidator AddField(
            string name,
            string type,
            bool required = false,
            double? min = null,
            double? max = null,
            string[] allowedValues = null,
            string description = null)
        {
            _fields.Add(item: new JsonFieldSchema
            {
                Name = name,
                Type = type,
                Required = required,
                Min = min,
                Max = max,
                AllowedValues = allowedValues,
                Description = description
            });
            return this;
        }

        /// <summary>
        /// Validates a JSON object string against the configured fields.
        /// Quoted date-like values remain strings; numeric fields require finite values.
        /// Json.NET comments and other parser extensions retain their existing parsing behavior.
        /// </summary>
        public JsonValidationResult Validate(string json)
        {
            JsonValidationResult result = new();

            if (string.IsNullOrWhiteSpace(value: json))
            {
                result.Errors.Add(item: $"[{_schemaName}] Empty or null JSON response");
                return result;
            }

            json = json.Trim();
            if (json.StartsWith(value: "```"))
            {
                int firstNewline = json.IndexOf(value: '\n');
                if (firstNewline >= 0) json = json.Substring(startIndex: firstNewline + 1);

                if (json.EndsWith(value: "```")) json = json.Substring(startIndex: 0, length: json.Length - 3);

                json = json.Trim();
            }

            JObject obj;
            try
            {
                using StringReader source = new(s: json);
                using JsonTextReader reader = new(reader: source) { DateParseHandling = DateParseHandling.None };
                obj = JObject.Load(reader: reader);
                // WHY: JObject.Load alone stops at the object; Parse also reads through the end
                // so trailing non-comment content must still fail validation.
                while (reader.Read())
                {
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add(item: $"[{_schemaName}] Invalid JSON: {ex.Message}");
                return result;
            }

            result.ParsedObject = obj;

            foreach (JsonFieldSchema field in _fields)
            {
                JToken token = obj[propertyName: field.Name];

                if (field.Required && (token == null || token.Type == JTokenType.Null))
                {
                    result.Errors.Add(item: $"[{_schemaName}] Missing required field '{field.Name}'");
                    continue;
                }

                if (token == null || token.Type == JTokenType.Null) continue;

                // WHY: Normalize ONCE and use the same value everywhere. CheckType lower-cased internally
                // while the range gate below compared the raw string, so a schema declaring "Number" or
                // "Integer" passed the type check and then skipped Min/Max entirely - an out-of-range
                // value was reported as valid.
                string normalizedType = field.Type?.ToLowerInvariant();

                if (!CheckType(token: token, expectedType: normalizedType, error: out string typeError))
                {
                    result.Errors.Add(item: $"[{_schemaName}] Field '{field.Name}': {typeError}");
                    continue;
                }

                if ((normalizedType == "number" || normalizedType == "integer") &&
                    token.Type != JTokenType.Null)
                {
                    double val = token.Value<double>();

                    if (field.Min.HasValue && val < field.Min.Value)
                        result.Errors.Add(
                            item:
                            $"[{_schemaName}] Field '{field.Name}': value {val} is below minimum {field.Min.Value}");

                    if (field.Max.HasValue && val > field.Max.Value)
                        result.Errors.Add(
                            item:
                            $"[{_schemaName}] Field '{field.Name}': value {val} exceeds maximum {field.Max.Value}");
                }

                if (field.AllowedValues != null && field.AllowedValues.Length > 0 &&
                    token.Type == JTokenType.String)
                {
                    string val = token.Value<string>();
                    bool found = false;
                    foreach (string allowed in field.AllowedValues)
                        if (string.Equals(a: val, b: allowed, comparisonType: StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }

                    if (!found)
                        result.Errors.Add(
                            item:
                            $"[{_schemaName}] Field '{field.Name}': value '{val}' is not in allowed values [{string.Join(separator: ", ", value: field.AllowedValues)}]");
                }
            }

            result.IsValid = result.Errors.Count == 0;
            return result;
        }

        /// <summary>
        /// Builds a compact schema description suitable for prompt injection.
        /// </summary>
        public string ToPromptDescription()
        {
            List<string> lines = new();
            lines.Add(item: $"JSON schema '{_schemaName}':");
            lines.Add(item: "{");
            foreach (JsonFieldSchema f in _fields)
            {
                string req = f.Required ? " (REQUIRED)" : "";
                string range = "";
                if (f.Min.HasValue || f.Max.HasValue)
                    range = $" range:[{f.Min?.ToString() ?? "..."},{f.Max?.ToString() ?? "..."}]";

                string allowed = f.AllowedValues != null
                    ? $" values:[{string.Join(separator: ",", value: f.AllowedValues)}]"
                    : "";
                string desc = !string.IsNullOrEmpty(value: f.Description) ? $" - {f.Description}" : "";
                lines.Add(item: $"  \"{f.Name}\": {f.Type}{req}{range}{allowed}{desc}");
            }

            lines.Add(item: "}");
            return string.Join(separator: "\n", values: lines);
        }

        /// <summary>Field count.</summary>
        public int FieldCount => _fields.Count;

        /// <summary>Schema name.</summary>
        public string SchemaName => _schemaName;

        private static bool CheckType(JToken token, string expectedType, out string error)
        {
            error = null;
            if ((expectedType == "number" || expectedType == "integer") &&
                (token.Type == JTokenType.Float || token.Type == JTokenType.Integer))
            {
                double numericValue = token.Value<double>();
                if (double.IsNaN(d: numericValue) || double.IsInfinity(d: numericValue))
                {
                    error = $"expected finite {expectedType} but got {numericValue}";
                    return false;
                }
            }

            switch (expectedType)
            {
                case "string":
                    if (token.Type != JTokenType.String)
                    {
                        error = $"expected string but got {token.Type}";
                        return false;
                    }

                    return true;

                case "number":
                    if (token.Type != JTokenType.Float && token.Type != JTokenType.Integer)
                    {
                        error = $"expected number but got {token.Type}";
                        return false;
                    }

                    return true;

                case "integer":
                    if (token.Type != JTokenType.Integer)
                    {
                        if (token.Type == JTokenType.Float)
                        {
                            double d = token.Value<double>();
                            if (Math.Abs(value: d - Math.Floor(d: d)) > 0.0001)
                            {
                                error = $"expected integer but got float {d}";
                                return false;
                            }

                            return true;
                        }

                        error = $"expected integer but got {token.Type}";
                        return false;
                    }

                    return true;

                case "boolean":
                    if (token.Type != JTokenType.Boolean)
                    {
                        error = $"expected boolean but got {token.Type}";
                        return false;
                    }

                    return true;

                case "array":
                    if (token.Type != JTokenType.Array)
                    {
                        error = $"expected array but got {token.Type}";
                        return false;
                    }

                    return true;

                case "object":
                    if (token.Type != JTokenType.Object)
                    {
                        error = $"expected object but got {token.Type}";
                        return false;
                    }

                    return true;

                default:
                    return true; // unknown type = pass
            }
        }
    }
}
