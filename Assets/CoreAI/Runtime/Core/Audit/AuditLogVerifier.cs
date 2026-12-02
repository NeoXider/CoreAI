using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreAI.Audit
{
    public readonly struct AuditVerifyResult
    {
        public AuditVerifyResult(bool ok, long lineCount, long firstBrokenSeq, string error, int chainResetCount = 0)
        {
            Ok = ok;
            LineCount = lineCount;
            FirstBrokenSeq = firstBrokenSeq;
            Error = error ?? "";
            ChainResetCount = chainResetCount;
        }

        public bool Ok { get; }
        public long LineCount { get; }
        public long FirstBrokenSeq { get; }
        public string Error { get; }
        public int ChainResetCount { get; }
    }

    /// <summary>
    /// Reads and verifies an audit.jsonl file written by AuditLogWriter.
    ///
    /// The canonical preimage of a stored line is that same line with the "hash" field set to
    /// the empty string (all other fields, including "ts" and "prevHash", unchanged). To verify,
    /// re-chain from genesis (prevHash=""): for each line, blank its "hash" field, recompute
    /// AuditHash.Chain(runningPrevHash, preimage) and compare against the stored "hash".
    /// </summary>
    public static class AuditLogVerifier
    {
        public static List<AuditEntry> ReadAll(string filePath)
        {
            List<AuditEntry> entries = new();
            if (!File.Exists(path: filePath)) return entries;

            foreach (string line in File.ReadAllLines(path: filePath))
            {
                if (string.IsNullOrWhiteSpace(value: line)) continue;

                JObject obj;
                try
                {
                    obj = ParseLine(line: line);
                }
                catch
                {
                    continue;
                }

                entries.Add(item: ToEntry(obj: obj));
            }

            return entries;
        }

        /// <summary>
        /// Verifies the chain. When <paramref name="hmacKey"/> is null or empty the plain SHA-256
        /// chain is checked (detects accidental corruption, truncation and reordering, but not
        /// adversarial tampering by whoever owns the file). Supply the non-empty key a keyed writer
        /// used to check an HMAC-SHA256 chain, which additionally resists tampering by a party that
        /// does not hold the key.
        /// </summary>
        public static AuditVerifyResult Verify(string filePath, string hmacKey = null)
        {
            if (!File.Exists(path: filePath))
                return new AuditVerifyResult(ok: true, lineCount: 0, firstBrokenSeq: -1, error: "");

            bool keyed = !string.IsNullOrEmpty(value: hmacKey);

            string prevHash = "";
            long lineCount = 0;
            int chainResetCount = 0;
            bool first = true;

            foreach (string rawLine in File.ReadAllLines(path: filePath))
            {
                if (string.IsNullOrWhiteSpace(value: rawLine)) continue;

                lineCount++;

                JObject obj;
                try
                {
                    obj = ParseLine(line: rawLine);
                }
                catch (Exception ex)
                {
                    return new AuditVerifyResult(ok: false, lineCount: lineCount, firstBrokenSeq: lineCount,
                        error: $"line {lineCount}: unparsable ({ex.Message})", chainResetCount: chainResetCount);
                }

                long seq = obj[propertyName: "Seq"]?.Value<long>() ?? lineCount;
                string storedPrevHash = (string)obj[propertyName: "prevHash"] ?? "";
                string storedHash = (string)obj[propertyName: "hash"] ?? "";
                bool chainReset = (int?)obj[propertyName: "Kind"] == (int)AuditEntryKind.ChainReset;

                // Anchored genesis: a file created by rotation starts with a RotationAnchor entry
                // whose own prevHash is the previous file's final hash, not "". Trust that stored
                // value as the seed for THIS file's chain so it still verifies standalone (the
                // cross-file link is embedded on disk rather than required at verify time).
                if (first && (int?)obj[propertyName: "Kind"] == (int)AuditEntryKind.RotationAnchor)
                    prevHash = storedPrevHash;

                if (chainReset)
                {
                    chainResetCount++;
                    if (!first)
                    {
                        // WHY: A ChainReset is only a legitimate genesis marker at the START of a file.
                        // Honouring one mid-file re-seeded prevHash from the line's OWN self-declared Kind,
                        // so anyone could truncate the journal after any entry, append a hand-made
                        // ChainReset line plus a forged tail, and still get Ok = true. Everything before a
                        // mid-file reset is unverifiable against what follows: report the break.
                        Logging.Log.Instance.Warn(
                            message:
                            $"[AuditLogVerifier] ChainReset encountered mid-file at line {lineCount} (seq {seq}) — possible tail truncation.",
                            tag: Logging.LogTag.Core);

                        return new AuditVerifyResult(ok: false, lineCount: lineCount, firstBrokenSeq: seq,
                            error: $"seq {seq}: ChainReset at line {lineCount} is not the first entry — the chain is " +
                                   "broken here (possible tail truncation or a forged restart)",
                            chainResetCount: chainResetCount);
                    }

                    prevHash = "";
                }

                first = false;

                if (storedPrevHash != prevHash)
                    return new AuditVerifyResult(ok: false, lineCount: lineCount, firstBrokenSeq: seq,
                        error: $"seq {seq}: prevHash does not match chain head", chainResetCount: chainResetCount);

                obj[propertyName: "hash"] = "";
                string preimage = obj.ToString(formatting: Formatting.None);
                string computedHash = keyed
                    ? AuditHash.HmacChain(key: hmacKey, prevHash: prevHash, jsonLine: preimage)
                    : AuditHash.Chain(prevHash: prevHash, jsonLine: preimage);

                if (computedHash != storedHash)
                    return new AuditVerifyResult(ok: false, lineCount: lineCount, firstBrokenSeq: seq,
                        error: $"seq {seq}: hash does not match recomputed chain value",
                        chainResetCount: chainResetCount);

                prevHash = computedHash;
            }

            return new AuditVerifyResult(ok: true, lineCount: lineCount, firstBrokenSeq: -1, error: "",
                chainResetCount: chainResetCount);
        }

        /// <summary>
        /// Verifies a rotated set of audit files in chronological order: each file must verify
        /// standalone (<see cref="Verify"/>), and each file after the first must open with a
        /// <see cref="AuditEntryKind.RotationAnchor"/> whose embedded <c>prevHash</c> equals the
        /// previous file's final line hash — i.e. the set is linked, not just individually valid.
        /// </summary>
        public static AuditVerifyResult VerifyChainedSet(IReadOnlyList<string> filePathsInChronologicalOrder,
            string hmacKey = null)
        {
            string expectedAnchorHash = null;
            long totalLines = 0;
            int totalChainResets = 0;

            for (int i = 0; i < filePathsInChronologicalOrder.Count; i++)
            {
                string path = filePathsInChronologicalOrder[index: i];
                AuditVerifyResult standalone = Verify(filePath: path, hmacKey: hmacKey);
                if (!standalone.Ok)
                    return new AuditVerifyResult(ok: false, lineCount: totalLines + standalone.LineCount,
                        firstBrokenSeq: standalone.FirstBrokenSeq,
                        error: $"{Path.GetFileName(path: path)}: {standalone.Error}",
                        chainResetCount: totalChainResets + standalone.ChainResetCount);

                totalChainResets += standalone.ChainResetCount;

                List<AuditEntry> entries = ReadAll(filePath: path);

                if (i > 0)
                {
                    bool linked = entries.Count > 0
                                  && entries[index: 0].Kind == AuditEntryKind.RotationAnchor
                                  && entries[index: 0].PrevHash == expectedAnchorHash;

                    if (!linked)
                        return new AuditVerifyResult(ok: false, lineCount: totalLines + standalone.LineCount,
                            firstBrokenSeq: entries.Count > 0 ? entries[index: 0].Seq : -1,
                            error:
                            $"{Path.GetFileName(path: path)}: rotation anchor does not link to previous file's final hash",
                            chainResetCount: totalChainResets);
                }

                totalLines += standalone.LineCount;
                expectedAnchorHash = entries.Count > 0 ? entries[index: entries.Count - 1].Hash : "";
            }

            return new AuditVerifyResult(ok: true, lineCount: totalLines, firstBrokenSeq: -1, error: "",
                chainResetCount: totalChainResets);
        }

        private static JObject ParseLine(string line)
        {
            using StringReader stringReader = new(s: line);
            using JsonTextReader jsonReader = new(reader: stringReader) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(reader: jsonReader);
        }

        private static AuditEntry ToEntry(JObject obj)
        {
            AuditEntryKind kind = (AuditEntryKind)(obj[propertyName: "Kind"]?.Value<int>() ?? 0);

            DateTime ts = default;
            string tsRaw = (string)obj[propertyName: "Ts"];
            if (!string.IsNullOrEmpty(value: tsRaw))
                DateTime.TryParse(
                    s: tsRaw,
                    provider: System.Globalization.CultureInfo.InvariantCulture,
                    styles: System.Globalization.DateTimeStyles.RoundtripKind,
                    result: out ts);

            return new AuditEntry(
                seq: obj[propertyName: "Seq"]?.Value<long>() ?? 0,
                kind: kind,
                traceId: (string)obj[propertyName: "TraceId"] ?? "",
                actor: (string)obj[propertyName: "Actor"] ?? "",
                model: (string)obj[propertyName: "Model"] ?? "",
                promptHash: (string)obj[propertyName: "PromptHash"] ?? "",
                toolName: (string)obj[propertyName: "ToolName"] ?? "",
                args: (string)obj[propertyName: "Args"] ?? "",
                policyDecision: (string)obj[propertyName: "PolicyDecision"] ?? "",
                result: (string)obj[propertyName: "Result"] ?? "",
                resultDetail: (string)obj[propertyName: "ResultDetail"] ?? "",
                durationMs: obj[propertyName: "DurationMs"]?.Value<double>() ?? 0,
                worldDiff: (string)obj[propertyName: "WorldDiff"] ?? "",
                rollbackHandle: (string)obj[propertyName: "RollbackHandle"] ?? "",
                prevHash: (string)obj[propertyName: "prevHash"] ?? "",
                hash: (string)obj[propertyName: "hash"] ?? "",
                sourceTag: (string)obj[propertyName: "SourceTag"] ?? "",
                ts: ts,
                role: (string)obj[propertyName: "Role"] ?? "");
        }
    }
}
