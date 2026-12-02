using System;
using CoreAI.Diagnostics;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using CoreAI.Ai;
using CoreAI.Infrastructure;
using Newtonsoft.Json;
using UnityEngine;

namespace CoreAI.Infrastructure.Llm
{
    /// <summary>Replaceable device-local credential storage, separate from exported configuration.</summary>
    public interface ICoreAiDeviceKeyStore
    {
        string Read(string id);
        bool Remember(string id);
        void Write(string id, string key, bool remember);
    }

    /// <summary>Session credentials with optional device-local persistence selected by the player.</summary>
    public static class CoreAiDeviceKeys
    {
        public const string DefaultHttpEndpoint = "$coreai/plain-http";
        private static readonly Dictionary<string, string> Session = new(comparer: StringComparer.Ordinal);
        private static ICoreAiDeviceKeyStore _store = new PlayerPrefsKeyStore();

        public static ICoreAiDeviceKeyStore Store
        {
            get => _store;
            set
            {
                _store = value ?? throw new ArgumentNullException(paramName: nameof(value));
                ResetSession();
            }
        }

        public static void ResetSession()
        {
            Session.Clear();
        }

        /// <summary>Normalized origin that owns a credential.</summary>
        public static string Origin(string baseUrl)
        {
            if (!Uri.TryCreate(uriString: baseUrl?.Trim(), uriKind: UriKind.Absolute, result: out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return "";
            return uri.Scheme + "://" + uri.IdnHost + ":" + uri.Port.ToString(provider: System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Whether a credential bound to the first URL can be sent to the second URL.</summary>
        public static bool SameOrigin(string first, string second)
        {
            string origin = Origin(baseUrl: first);
            return origin.Length > 0 && origin == Origin(baseUrl: second);
        }

        public static string LegacySlot(string baseUrl)
        {
            string origin = Origin(baseUrl: baseUrl);
            return origin.Length > 0 ? DefaultHttpEndpoint + "\n" + origin : "";
        }

        internal static string EndpointSlot(LlmEndpointDescriptor descriptor)
        {
            string origin = Origin(baseUrl: descriptor.BaseUrl);
            return origin.Length == 0 || string.IsNullOrWhiteSpace(value: descriptor.CredentialRevision)
                ? "" : "endpoint\n" + descriptor.EndpointId + "\n" + origin + "\n" + descriptor.CredentialRevision;
        }

        public static bool RememberEndpoint(LlmEndpointDescriptor descriptor)
        {
            string slot = EndpointSlot(descriptor: descriptor);
            return slot.Length == 0 || Remember(id: slot);
        }

        internal static void SaveEndpoint(LlmEndpointDescriptor descriptor, string key, bool remember)
        {
            string slot = EndpointSlot(descriptor: descriptor);
            if (slot.Length > 0) Set(id: slot, key: key, remember: remember);
        }

        internal static void ForgetEndpoint(LlmEndpointDescriptor descriptor)
        {
            string slot = EndpointSlot(descriptor: descriptor);
            if (slot.Length > 0) Forget(id: slot);
        }

        public static bool Remember(string id)
        {
            return Store.Remember(id: id);
        }

        public static string Get(string id)
        {
            if (string.IsNullOrEmpty(value: id)) return "";
            string scope = CoreAiStorageRoot.CoreAiDirectory + "\n" + id;
            if (!Session.TryGetValue(key: scope, value: out string key))
                Session[key: scope] = key = Store.Read(id: id) ?? "";
            return key;
        }

        public static void Set(string id, string key, bool remember)
        {
            if (string.IsNullOrEmpty(value: id))
                throw new ArgumentException(message: "An endpoint ID is required.", paramName: nameof(id));
            Store.Write(id: id, key: key ?? "", remember: remember);
            Session[key: CoreAiStorageRoot.CoreAiDirectory + "\n" + id] = key ?? "";
        }

        public static void Forget(string id)
        {
            Set(id: id, key: "", remember: Remember(id: id));
        }

        private sealed class PlayerPrefsKeyStore : ICoreAiDeviceKeyStore
        {
            private static string Prefix(string id)
            {
                return "CoreAI.DeviceKey." +
                       Convert.ToBase64String(
                           inArray: System.Text.Encoding.UTF8.GetBytes(s: CoreAiStorageRoot.CoreAiDirectory + "\n" +
                                                                          (id ?? "")));
            }

            public string Read(string id)
            {
                return PlayerPrefs.GetString(key: Prefix(id: id) + ".key", defaultValue: "");
            }

            public bool Remember(string id)
            {
                return PlayerPrefs.GetInt(key: Prefix(id: id) + ".remember", defaultValue: 1) != 0;
            }

            public void Write(string id, string key, bool remember)
            {
                string prefix = Prefix(id: id);
                PlayerPrefs.SetInt(key: prefix + ".remember", value: remember ? 1 : 0);
                if (remember && !string.IsNullOrEmpty(value: key))
                    PlayerPrefs.SetString(key: prefix + ".key", value: key);
                else PlayerPrefs.DeleteKey(key: prefix + ".key");
                PlayerPrefs.Save();
            }
        }
    }

    /// <summary>One endpoint/model's measured usage. Only totals are persisted.</summary>
    public sealed class LlmEndpointUsage
    {
        public string EndpointId { get; set; } = "";
        public string Model { get; set; } = "";
        public string PricingHost { get; set; } = "";
        public bool IsLocal { get; set; }
        public LlmUsageCounters Total { get; set; } = new();

        [JsonIgnore]
        public LlmUsageCounters Session { get; set; } = new();

        [JsonIgnore]
        public LlmUsageCounters LastTurn { get; set; } = new();

        [JsonIgnore]
        public string LastTrace { get; set; } = "";

        internal long LastTurnSequence { get; set; }
        internal LlmUsageCounters LatestTurn { get; } = new();
    }

    /// <summary>Credential-free device usage state.</summary>
    public sealed class LlmUsageState
    {
        public int AttributionVersion { get; set; }
        public List<LlmEndpointUsage> Totals { get; set; } = new();
        public Dictionary<string, LlmTokenPrices> Prices { get; set; } = new();
    }

    /// <summary>Replaceable persistence boundary for measured API usage.</summary>
    public interface ILlmUsageTotalsStore
    {
        LlmUsageState Load();
        void Save(LlmUsageState state);
    }

    /// <summary>Measured usage shared by both chats and Hub pages; recording never calls Unity APIs.</summary>
    public static class CoreAiApiUsage
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<(string Endpoint, string Model, string Host, bool Local), LlmEndpointUsage> Rows = new();
        private static readonly Dictionary<string, LlmTokenPrices> Prices = new(comparer: StringComparer.Ordinal);
        private static readonly Dictionary<string, LlmRequestTiming> Timings = new(comparer: StringComparer.Ordinal);
        private static LlmPriceTable _routerCatalogue;
        private static bool _routerCatalogueLoading;
        private static int _storeGeneration;
        private static LlmPriceTable _priceTable = BuiltInLlmPrices.Table;
        private static int _activeRequests;
        private static bool _lastRequestIsLocal;
        private static readonly MeasuredUsageTracker DefaultTracker = new();
        private static ICoreAiUsageTracker _tracker = DefaultTracker;
        private static string _latestTrace = "";
        private static long _latestTurnSequence;
        private static long? _lastRequestPromptTokens;
        private static int? _lastRequestContextWindowTokens;
        private static string _lastRequestEndpoint = "";
        private static ILlmUsageTotalsStore _store = new PlayerPrefsUsageStore();
        private static bool _loaded;
        private static bool _dirty;
        public static string PersistenceError { get; private set; } = "";

        /// <summary>
        /// Replaceable reporting service over measured usage. Assign null to restore the default adapter.
        /// Rebind UI subscriptions when replacing the service; custom services own their notifications.
        /// </summary>
        public static ICoreAiUsageTracker Tracker
        {
            get
            {
                lock (Gate)
                {
                    return _tracker;
                }
            }
            set
            {
                lock (Gate)
                {
                    _tracker = value ?? DefaultTracker;
                }
            }
        }

        /// <summary>Published rates used on the next snapshot. Assign null to restore the built-in table.</summary>
        public static LlmPriceTable PriceTable
        {
            get
            {
                lock (Gate)
                    return _priceTable;
            }
            set
            {
                lock (Gate)
                    _priceTable = value ?? BuiltInLlmPrices.Table;
                DefaultTracker.NotifyChanged();
            }
        }

        internal static Task EnsurePriceCatalogue(string endpoint, string host)
        {
            if (host != OpenRouterLlmPrices.Host) return Task.CompletedTask;
            string id = string.IsNullOrEmpty(value: endpoint) ? CoreAiDeviceKeys.DefaultHttpEndpoint : endpoint;
            int generation;
            lock (Gate)
            {
                if (_routerCatalogue != null || _routerCatalogueLoading ||
                    (Prices.TryGetValue(key: id, value: out LlmTokenPrices price) && HasRates(prices: price)))
                    return Task.CompletedTask;
                _routerCatalogueLoading = true;
                generation = _storeGeneration;
            }

            return LoadRouterCatalogueAsync(generation: generation);
        }

        private static async Task LoadRouterCatalogueAsync(int generation)
        {
            LlmPriceTable table = null;
            try
            {
                ILlmConnectionHttp http = CoreAiBackend.ConnectionHttp;
                if (http == null) return;
#if COREAI_LLM
                if (http is UnityWebRequestLlmConnectionHttp)
                    await UniTask.SwitchToMainThread();
#endif
                table = await OpenRouterLlmPrices.FetchAsync(http: http);
            }
            catch (Exception)
            {
                // WHY: pricing is optional. The next request can retry a failed fetch.
            }
            finally
            {
                bool changed = false;
                lock (Gate)
                {
                    if (generation == _storeGeneration)
                    {
                        _routerCatalogue = table;
                        _routerCatalogueLoading = false;
                        changed = table != null;
                    }
                }

                if (changed) DefaultTracker.NotifyChanged();
            }
        }

        private static bool HasRates(LlmTokenPrices prices) =>
            prices.Input.HasValue || prices.Output.HasValue || prices.CacheRead.HasValue || prices.CacheWrite.HasValue;

        internal static bool UsesDeviceUsageStore(ICoreAiUsageTracker tracker)
        {
            return ReferenceEquals(objA: tracker, objB: DefaultTracker);
        }

        public static ILlmUsageTotalsStore Store
        {
            get => _store;
            set
            {
                lock (Gate)
                {
                    _store = value ?? throw new ArgumentNullException(paramName: nameof(value));
                    Rows.Clear();
                    Prices.Clear();
                    _routerCatalogue = null;
                    _routerCatalogueLoading = false;
                    _storeGeneration++;
                    Timings.Clear();
                    _latestTrace = "";
                    _latestTurnSequence = 0;
                    _lastRequestPromptTokens = null;
                    _lastRequestContextWindowTokens = null;
                    _lastRequestEndpoint = "";
                    _lastRequestIsLocal = false;
                    _loaded = false;
                    _dirty = false;
                    PersistenceError = "";
                }

                DefaultTracker.NotifyChanged();
            }
        }

        /// <summary>Clears stale context occupancy before a new request, without changing measured totals or persistence.</summary>
        public static void BeginRequest(int contextWindowTokens)
        {
            lock (Gate)
            {
                _lastRequestPromptTokens = null;
                _lastRequestContextWindowTokens = contextWindowTokens;
                _lastRequestIsLocal = false;
            }

            DefaultTracker.NotifyChanged();
        }

        internal static ActiveRequest TrackRequest(int contextWindowTokens, bool local)
        {
            lock (Gate)
            {
                _activeRequests++;
                _lastRequestIsLocal = local;
                _lastRequestPromptTokens = null;
                _lastRequestContextWindowTokens = contextWindowTokens;
            }
            DefaultTracker.NotifyChanged();
            return new ActiveRequest();
        }

        internal struct ActiveRequest : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(location1: ref _disposed, value: 1) != 0) return;
                lock (Gate)
                    _activeRequests--;
                DefaultTracker.NotifyChanged();
            }
        }

        public static void Record(string endpoint, string model, string trace, int? input, int? output,
            int? reasoning, int? cacheRead, int? cacheWrite)
        {
            Record(endpoint: endpoint, model: model, trace: trace, input: input, output: output, reasoning: reasoning,
                cacheRead: cacheRead, cacheWrite: cacheWrite, contextWindowTokens: null);
        }

        /// <summary>Records measured counters and the latest request's actual context capacity without persisting request metadata.</summary>
        public static void Record(string endpoint, string model, string trace, int? input, int? output,
            int? reasoning, int? cacheRead, int? cacheWrite, int? contextWindowTokens)
        {
            Record(endpoint: endpoint, model: model, trace: trace, input: input, output: output, reasoning: reasoning,
                cacheRead: cacheRead, cacheWrite: cacheWrite, contextWindowTokens: contextWindowTokens,
                pricingHost: null, local: false);
        }

        internal static void Record(string endpoint, string model, string trace, int? input, int? output,
            int? reasoning, int? cacheRead, int? cacheWrite, int? contextWindowTokens, string pricingHost, bool local)
        {
            if (!input.HasValue && !output.HasValue && !reasoning.HasValue && !cacheRead.HasValue &&
                !cacheWrite.HasValue) return;
            endpoint = string.IsNullOrEmpty(value: endpoint) ? CoreAiDeviceKeys.DefaultHttpEndpoint : endpoint;
            model = string.IsNullOrEmpty(value: model) ? "(model not reported)" : model;
            long inputCount = Math.Max(val1: 0, val2: input ?? 0);
            long outputCount = Math.Max(val1: 0, val2: output ?? 0);
            long reasoningCount = Math.Max(val1: 0, val2: reasoning ?? 0);
            long cacheReadCount = Math.Max(val1: 0, val2: cacheRead ?? 0);
            long cacheWriteCount = Math.Max(val1: 0, val2: cacheWrite ?? 0);
            lock (Gate)
            {
                _lastRequestPromptTokens = input.HasValue ? inputCount : (long?)null;
                _lastRequestContextWindowTokens = contextWindowTokens;
                _lastRequestEndpoint = endpoint;
                if (string.IsNullOrEmpty(value: trace) || _latestTrace != trace) _latestTurnSequence++;
                _latestTrace = trace ?? "";
                (string Endpoint, string Model, string Host, bool Local) id = (endpoint, model, pricingHost ?? "", local);
                if (!Rows.TryGetValue(key: id, value: out LlmEndpointUsage row))
                    Rows[key: id] = row = new LlmEndpointUsage
                    {
                        EndpointId = endpoint, Model = model, PricingHost = id.Host, IsLocal = local
                    };

                if (row.LastTurnSequence != _latestTurnSequence)
                    row.LatestTurn.Clear();
                if (string.IsNullOrEmpty(value: trace) || row.LastTrace != trace)
                    row.LastTurn.Clear();
                row.LastTurnSequence = _latestTurnSequence;
                row.LastTrace = _latestTrace;
                row.Total.Add(input: inputCount, output: outputCount, reasoning: reasoningCount,
                    cacheRead: cacheReadCount, cacheWrite: cacheWriteCount);
                row.Session.Add(input: inputCount, output: outputCount, reasoning: reasoningCount,
                    cacheRead: cacheReadCount, cacheWrite: cacheWriteCount);
                row.LastTurn.Add(input: inputCount, output: outputCount, reasoning: reasoningCount,
                    cacheRead: cacheReadCount, cacheWrite: cacheWriteCount);
                row.LatestTurn.Add(input: inputCount, output: outputCount, reasoning: reasoningCount,
                    cacheRead: cacheReadCount, cacheWrite: cacheWriteCount);
                _dirty = true;
            }

            DefaultTracker.NotifyChanged();
        }

        public static void SetPrices(string endpoint, double? input, double? output)
        {
            LlmTokenPrices prices = GetPrices(endpoint: endpoint);
            SetPrices(endpoint: endpoint, input: input, output: output, cacheRead: prices.CacheRead,
                cacheWrite: prices.CacheWrite);
        }

        /// <summary>Sets standard and cache prices for the endpoint's usage estimates.</summary>
        public static void SetPrices(string endpoint, double? input, double? output, double? cacheRead, double? cacheWrite)
        {
            foreach (double? price in new[] { input, output, cacheRead, cacheWrite })
                if (price.HasValue && (price < 0 || double.IsNaN(d: price.Value) || double.IsInfinity(d: price.Value)))
                    throw new ArgumentException(message: "Prices must be blank or finite non-negative USD amounts.");
            Flush();
            lock (Gate)
            {
                Prices[key: endpoint] = new LlmTokenPrices { Input = input, Output = output, CacheRead = cacheRead, CacheWrite = cacheWrite };
                _dirty = true;
            }

            DefaultTracker.NotifyChanged();
        }

        public static LlmTokenPrices GetPrices(string endpoint)
        {
            Flush();
            lock (Gate)
            {
                return Prices.TryGetValue(key: endpoint, value: out LlmTokenPrices price)
                    ? price.Copy()
                    : new LlmTokenPrices();
            }
        }

        /// <summary>
        /// Records the latest request's timing of <paramref name="endpoint"/> (time to the first response event and the
        /// first text, in milliseconds). Session-only: never persisted. Recording never calls Unity APIs.
        /// </summary>
        public static void RecordRequestTiming(string endpoint, double? timeToFirstEventMs, double? timeToFirstTextMs)
        {
            if (!timeToFirstEventMs.HasValue && !timeToFirstTextMs.HasValue) return;

            endpoint = string.IsNullOrEmpty(value: endpoint) ? CoreAiDeviceKeys.DefaultHttpEndpoint : endpoint;
            lock (Gate)
            {
                Timings[key: endpoint] = new LlmRequestTiming
                {
                    TimeToFirstEventMs = timeToFirstEventMs, TimeToFirstTextMs = timeToFirstTextMs
                };
            }

            DefaultTracker.NotifyChanged();
        }

        /// <summary>The latest request's timing of <paramref name="endpoint"/>; null when none was recorded.</summary>
        public static LlmRequestTiming GetLastRequestTiming(string endpoint)
        {
            lock (Gate)
            {
                return endpoint != null && Timings.TryGetValue(key: endpoint, value: out LlmRequestTiming timing)
                    ? new LlmRequestTiming
                    {
                        TimeToFirstEventMs = timing.TimeToFirstEventMs, TimeToFirstTextMs = timing.TimeToFirstTextMs
                    }
                    : null;
            }
        }

        /// <summary>
        /// The prices of <paramref name="endpoint"/> already loaded, without loading or saving (safe off the main
        /// thread); false when none are known yet.
        /// </summary>
        public static bool TryPeekPrices(string endpoint, out LlmTokenPrices prices)
        {
            lock (Gate)
            {
                if (endpoint != null && Prices.TryGetValue(key: endpoint, value: out LlmTokenPrices price))
                {
                    prices = price.Copy();
                    return true;
                }
            }

            prices = null;
            return false;
        }

        public static IReadOnlyList<LlmEndpointUsage> Snapshot()
        {
            Flush();
            lock (Gate)
            {
                return Rows.Values.GroupBy(row => (row.EndpointId, row.Model)).Select(group =>
                {
                    LlmEndpointUsage latest = group.OrderByDescending(row => row.LastTurnSequence).First();
                    LlmEndpointUsage total = new()
                    {
                        EndpointId = group.Key.EndpointId,
                        Model = group.Key.Model,
                        PricingHost = group.All(row => row.PricingHost == latest.PricingHost) ? latest.PricingHost : "",
                        IsLocal = group.All(row => row.IsLocal)
                    };
                    foreach (LlmEndpointUsage row in group)
                    {
                        total.Total.Add(other: row.Total);
                        total.Session.Add(other: row.Session);
                        if (row.LastTurnSequence == latest.LastTurnSequence || (latest.LastTrace.Length > 0 &&
                            row.LastTrace == latest.LastTrace))
                            total.LastTurn.Add(other: row.LastTurn);
                    }

                    return total;
                }).ToArray();
            }
        }

        public static void Reset(string endpoint)
        {
            Flush();
            lock (Gate)
            {
                if (_lastRequestEndpoint == endpoint)
                {
                    _lastRequestPromptTokens = null;
                    _lastRequestContextWindowTokens = null;
                }

                if (_lastRequestEndpoint == endpoint) _lastRequestIsLocal = false;
                foreach ((string Endpoint, string Model, string Host, bool Local) id in
                         Rows.Keys.Where(key => key.Endpoint == endpoint).ToArray())
                    Rows.Remove(key: id);

                Timings.Remove(key: endpoint ?? "");

                _dirty = true;
            }

            Flush();
            DefaultTracker.NotifyChanged();
        }

        /// <summary>Loads and flushes on the player's main thread, including when the Hub is collapsed.</summary>
        public static void Flush()
        {
            bool changed = false;
            lock (Gate)
            {
                try
                {
                    if (!_loaded)
                    {
                        LlmUsageState loaded = Store.Load() ?? new LlmUsageState();
                        foreach (LlmEndpointUsage saved in loaded.Totals ?? new List<LlmEndpointUsage>())
                        {
                            // WHY: older rows used the last request's origin for the whole total.
                            string host = loaded.AttributionVersion > 0 ? saved.PricingHost ?? "" : "";
                            bool local = loaded.AttributionVersion > 0 && saved.IsLocal;
                            (string Endpoint, string Model, string Host, bool Local) id =
                                (saved.EndpointId, saved.Model, host, local);
                            if (Rows.TryGetValue(key: id, value: out LlmEndpointUsage current))
                            {
                                if (saved.Total != null) current.Total.Add(other: saved.Total);
                            }
                            else
                                Rows[key: id] = new LlmEndpointUsage
                                {
                                    EndpointId = saved.EndpointId, Model = saved.Model, PricingHost = host,
                                    IsLocal = local, Total = saved.Total?.Copy() ?? new LlmUsageCounters()
                                };
                            changed = true;
                        }

                        foreach (KeyValuePair<string, LlmTokenPrices> price in loaded.Prices ??
                                                                               new Dictionary<string, LlmTokenPrices>())
                            if (!Prices.ContainsKey(key: price.Key) && price.Value != null)
                            {
                                Prices[key: price.Key] = price.Value.Copy();
                                changed = true;
                            }

                        _loaded = true;
                    }

                    if (_dirty)
                    {
                        Store.Save(state: new LlmUsageState
                        {
                            AttributionVersion = 1,
                            Totals = Rows.Values.Select(row => new LlmEndpointUsage
                            {
                                EndpointId = row.EndpointId, Model = row.Model, PricingHost = row.PricingHost, IsLocal = row.IsLocal, Total = row.Total.Copy()
                            }).ToList(),
                            Prices = Prices.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), comparer: StringComparer.Ordinal)
                        });
                        _dirty = false;
                    }

                    PersistenceError = "";
                }
                catch (Exception ex)
                {
                    PersistenceError = "Usage totals could not be saved: " + ex.Message;
                }
            }

            if (changed) DefaultTracker.NotifyChanged();
        }

        private sealed class MeasuredUsageTracker : ICoreAiUsageTracker
        {
            private readonly object _subscriberGate = new();
            private Action _changed;
            private Delegate[] _handlers = Array.Empty<Delegate>();

            public event Action Changed
            {
                add
                {
                    lock (_subscriberGate)
                    {
                        _changed += value;
                        Volatile.Write(location: ref _handlers, value: _changed?.GetInvocationList() ?? Array.Empty<Delegate>());
                    }
                }
                remove
                {
                    lock (_subscriberGate)
                    {
                        _changed -= value;
                        Volatile.Write(location: ref _handlers, value: _changed?.GetInvocationList() ?? Array.Empty<Delegate>());
                    }
                }
            }

            public CoreAiUsageSnapshot GetSnapshot()
            {
                lock (Gate)
                {
                    List<CoreAiEndpointUsageSnapshot> endpoints = new();
                    AmountBuilder last = new();
                    AmountBuilder session = new();
                    foreach (IGrouping<(string EndpointId, string Model), LlmEndpointUsage> group in
                             Rows.Values.GroupBy(row => (row.EndpointId, row.Model)))
                    {
                        AmountBuilder rowLast = new();
                        AmountBuilder rowSession = new();
                        AmountBuilder rowTotal = new();
                        foreach (LlmEndpointUsage row in group)
                        {
                            if (row.LastTurnSequence == _latestTurnSequence)
                            {
                                CoreAiUsageAmount turn = Amount(row: row, tokens: row.LatestTurn);
                                last.Add(amount: turn);
                                rowLast.Add(amount: turn);
                            }
                            CoreAiUsageAmount current = Amount(row: row, tokens: row.Session);
                            session.Add(amount: current);
                            rowSession.Add(amount: current);
                            rowTotal.Add(amount: Amount(row: row, tokens: row.Total));
                        }

                        endpoints.Add(item: new CoreAiEndpointUsageSnapshot(endpointId: group.Key.EndpointId,
                            model: group.Key.Model, lastTurn: rowLast.Build(), session: rowSession.Build(),
                            total: rowTotal.Build()));
                    }

                    return new CoreAiUsageSnapshot(lastTurn: last.Build(), session: session.Build(emptyIsLocal: _lastRequestIsLocal),
                        endpoints: endpoints, lastRequestPromptTokens: _lastRequestPromptTokens,
                        contextWindowTokens: _lastRequestContextWindowTokens, activeRequests: _activeRequests,
                        lastRequestIsLocal: _lastRequestIsLocal);
                }
            }

            private sealed class AmountBuilder
            {
                private readonly LlmUsageCounters _tokens = new();
                private double? _cost = 0d;
                private bool _allLocal = true;
                private DateTimeOffset? _date;

                public void Add(CoreAiUsageAmount amount)
                {
                    LlmUsageCounters counts = amount.Tokens;
                    if (IsEmpty(tokens: counts)) return;
                    _tokens.Add(other: counts);
                    _cost += amount.EstimatedCost;
                    _allLocal &= amount.IsLocal;
                    _date = EarlierDate(current: _date, candidate: amount.PriceTableDate);
                }

                public CoreAiUsageAmount Build(bool emptyIsLocal = false) =>
                    new(tokens: _tokens, estimatedCost: _cost,
                        isLocal: IsEmpty(tokens: _tokens) ? emptyIsLocal : _allLocal, priceTableDate: _date);
            }

            private static bool IsEmpty(LlmUsageCounters tokens) =>
                tokens.Input == 0 && tokens.Output == 0 && tokens.Reasoning == 0 &&
                tokens.CacheRead == 0 && tokens.CacheWrite == 0;

            private static DateTimeOffset? EarlierDate(DateTimeOffset? current, DateTimeOffset? candidate) =>
                current == null || candidate < current ? candidate : current;

            private static CoreAiUsageAmount Amount(LlmEndpointUsage row, LlmUsageCounters tokens)
            {
                if (row.IsLocal)
                    return new CoreAiUsageAmount(tokens: tokens, estimatedCost: 0d, isLocal: true);
                if (IsEmpty(tokens: tokens))
                    return new CoreAiUsageAmount(tokens: tokens, estimatedCost: 0d);
                if (Prices.TryGetValue(key: row.EndpointId, value: out LlmTokenPrices manual) && HasRates(prices: manual))
                    return new CoreAiUsageAmount(tokens: tokens, estimatedCost: manual.Estimate(counts: tokens));

                LlmPriceTable table = _priceTable;
                LlmTokenPrices rates = table.Find(host: row.PricingHost, model: row.Model);
                if (rates == null && row.PricingHost == OpenRouterLlmPrices.Host)
                {
                    table = _routerCatalogue;
                    rates = table?.Find(host: row.PricingHost, model: row.Model);
                }

                double? cost = tokens.CacheRead > 0 && rates?.CacheRead == null ? null : rates?.Estimate(counts: tokens);
                return new CoreAiUsageAmount(tokens: tokens, estimatedCost: cost, isLocal: false,
                    priceTableDate: cost.HasValue ? table.AsOf : (DateTimeOffset?)null);
            }

            internal void NotifyChanged()
            {
                foreach (Action handler in Volatile.Read(location: ref _handlers))
                    try
                    {
                        handler();
                    }
                    // WHY: reporting must complete even if a subscriber fails; Unity logging is unsafe here.
                    catch (Exception)
                    {
                    }
            }
        }

        private sealed class PlayerPrefsUsageStore : ILlmUsageTotalsStore
        {
            private static string Key => "CoreAI.ApiUsage." +
                                         Convert.ToBase64String(
                                             inArray: System.Text.Encoding.UTF8.GetBytes(s: CoreAiStorageRoot
                                                 .CoreAiDirectory));

            public LlmUsageState Load()
            {
                return JsonConvert.DeserializeObject<LlmUsageState>(
                    value: PlayerPrefs.GetString(key: Key, defaultValue: "{}"));
            }

            public void Save(LlmUsageState state)
            {
                PlayerPrefs.SetString(key: Key, value: JsonConvert.SerializeObject(value: state));
                PlayerPrefs.Save();
            }
        }
    }

    /// <summary>Serializable role-to-profile assignment.</summary>
    public sealed class LlmPersistedRoleProfile
    {
        public string RolePattern { get; set; } = "";
        public string ProfileId { get; set; } = "";
    }

    /// <summary>Versioned persisted endpoint registry state without session credentials.</summary>
    public sealed class LlmEndpointRegistryState
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public IReadOnlyList<LlmEndpointDescriptor> Endpoints { get; set; } = Array.Empty<LlmEndpointDescriptor>();
        public IReadOnlyList<LlmRuntimeProfile> Profiles { get; set; } = Array.Empty<LlmRuntimeProfile>();
        public string PlayerChatRole { get; set; } = "";

        public IReadOnlyList<LlmPersistedRoleProfile> RoleProfiles { get; set; } =
            Array.Empty<LlmPersistedRoleProfile>();
    }

    /// <summary>Persistence boundary for runtime endpoint configuration.</summary>
    public interface ILlmEndpointRegistryStore
    {
        LlmEndpointRegistryState Load();
        void Save(LlmEndpointRegistryState state);
    }

    /// <summary>Reports a failed durable save even when the runtime configuration has already changed.</summary>
    public interface ILlmEndpointRegistryPersistenceStatus
    {
        string PersistenceError { get; }
    }

    /// <summary>Optional session credential access for a device-local settings UI.</summary>
    public interface ILlmEndpointCredentialController
    {
        string GetEndpointKey(string endpointId);
        void ForgetEndpointKey(string endpointId);
    }

    /// <summary>Optional endpoint capability that persists reasoning changes without reactivation.</summary>
    public interface ILlmEndpointThinkingController
    {
        void SetEndpointThinking(string endpointId, LlmReasoningEffort effort);
    }

    /// <summary>
    /// Optional endpoint capability that changes and persists the HTTP API surface (<see cref="LlmApiSurface"/>)
    /// without reactivation; the next request of a running endpoint uses it.
    /// </summary>
    public interface ILlmEndpointApiSurfaceController
    {
        void SetEndpointApiSurface(string endpointId, LlmApiSurface surface);
    }

    /// <summary>Updates and persists the Anthropic Messages prompt-cache policy without reconnecting.</summary>
    public interface ILlmEndpointAnthropicCacheController
    {
        void SetEndpointAnthropicPromptCache(string endpointId, AnthropicPromptCache policy);
    }

    /// <summary>Updates player-entered prices without reconnecting an endpoint.</summary>
    public interface ILlmEndpointPricingController
    {
        void SetEndpointPrices(string endpointId, double? input, double? output);
    }

    /// <summary>
    /// JSON endpoint registry store rooted under CoreAI persistent data. Instances sharing a canonical
    /// path serialize reads and atomic writes; the last successful save replaces the complete snapshot.
    /// </summary>
    public sealed class FileLlmEndpointRegistryStore : ILlmEndpointRegistryStore
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore
        };

        private static readonly ConcurrentDictionary<string, object> PathLocks = new(
            comparer: Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly string _path;

        /// <summary>The resolved storage file; internal test seam for storage-root checks.</summary>
        internal string StoragePath => _path;

        private readonly object _gate;
        private readonly Func<bool> _sync;

        public FileLlmEndpointRegistryStore(string path = null)
            : this(path: path, sync: CoreAiWebGlPersistence.Sync)
        {
        }

        internal FileLlmEndpointRegistryStore(string path, Func<bool> sync)
        {
            _sync = sync ?? throw new ArgumentNullException(paramName: nameof(sync));
            _path = Path.GetFullPath(path: string.IsNullOrWhiteSpace(value: path)
                ? CoreAiStorageRoot.Combine("llm-endpoints.json")
                : path);
            _gate = PathLocks.GetOrAdd(key: _path, _ => new object());
        }

        public LlmEndpointRegistryState Load()
        {
            lock (_gate)
            {
                if (!File.Exists(path: _path)) return new LlmEndpointRegistryState();

                try
                {
                    string json = File.ReadAllText(path: _path);
                    LlmEndpointRegistryState state = JsonConvert.DeserializeObject<LlmEndpointRegistryState>(
                        value: json, settings: JsonSettings);
                    return state?.SchemaVersion == LlmEndpointRegistryState.CurrentSchemaVersion
                        ? Sanitize(state: state)
                        : new LlmEndpointRegistryState();
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(message: $"[CoreAI] Could not load LLM endpoint registry: {ex.Message}");
                    return new LlmEndpointRegistryState();
                }
            }
        }

        public void Save(LlmEndpointRegistryState state)
        {
            using RuntimeLongFrame.Measurement work = RuntimeLongFrame.Measure(work: RuntimeFrameWork.SettingsWrite);
            lock (_gate)
            {
                LlmEndpointRegistryState safe = Sanitize(state: state ?? new LlmEndpointRegistryState());
                string directory = Path.GetDirectoryName(path: _path);
                if (!string.IsNullOrWhiteSpace(value: directory)) Directory.CreateDirectory(path: directory);

                string temp = _path + "." + Guid.NewGuid().ToString(format: "N") + ".tmp";

                try
                {
                    File.WriteAllText(path: temp,
                        contents: JsonConvert.SerializeObject(value: safe, settings: JsonSettings));
                    if (File.Exists(path: _path))
                        // WHY File.Replace and not delete-then-move: File.Replace swaps the temp
                        // file into place atomically. Deleting _path first and then moving temp
                        // over it is two separate filesystem operations — if the process dies
                        // between them, every endpoint in the registry is lost.
                        File.Replace(sourceFileName: temp, destinationFileName: _path, destinationBackupFileName: null);
                    else
                        File.Move(sourceFileName: temp, destFileName: _path);
                }
                finally
                {
                    if (File.Exists(path: temp))
                        try
                        {
                            File.Delete(path: temp);
                        }
                        catch (IOException)
                        {
                        }
                }

                if (!_sync())
                    throw new IOException(
                        message: "Endpoint settings are only in memory: WebGL automatic persistence is not enabled.");
            }
        }

        private static LlmEndpointRegistryState Sanitize(LlmEndpointRegistryState state)
        {
            return new LlmEndpointRegistryState
            {
                SchemaVersion = LlmEndpointRegistryState.CurrentSchemaVersion,
                PlayerChatRole = state.PlayerChatRole?.Trim() ?? "",
                Endpoints = (state.Endpoints ?? Array.Empty<LlmEndpointDescriptor>())
                    .Where(endpoint => endpoint != null)
                    .Select(selector: CloneDescriptor)
                    .ToArray(),
                Profiles = (state.Profiles ?? Array.Empty<LlmRuntimeProfile>())
                    .Where(profile => profile != null)
                    .Select(selector: CloneProfile)
                    .ToArray(),
                RoleProfiles = (state.RoleProfiles ?? Array.Empty<LlmPersistedRoleProfile>())
                    .Where(assignment => assignment != null)
                    .Select(assignment => new LlmPersistedRoleProfile
                    {
                        RolePattern = assignment.RolePattern?.Trim() ?? "",
                        ProfileId = assignment.ProfileId?.Trim() ?? ""
                    })
                    .ToArray()
            };
        }

        /// <summary>Copies all serialized endpoint properties for isolated runtime editing.</summary>
        public static LlmEndpointDescriptor CloneDescriptor(LlmEndpointDescriptor source) =>
            CloneDescriptor(source: source, includeCompatibility: true);

        /// <summary>Copies the endpoint for an editor, optionally dropping observations tied to the saved configuration.</summary>
        public static LlmEndpointDescriptor CloneDescriptor(LlmEndpointDescriptor source, bool includeCompatibility)
        {
            // WHY: the runtime editor must preserve properties added after its UI was written.
            LlmEndpointDescriptor copy = JsonConvert.DeserializeObject<LlmEndpointDescriptor>(
                value: JsonConvert.SerializeObject(value: source));
            copy.EndpointId = copy.EndpointId?.Trim() ?? "";
            if (!includeCompatibility) copy.RequestCompatibility = null;
            // WHY: the Test-connection proof is [JsonIgnore], but it travels with the editor draft so Save can
            // check it against the committed request. Keep it when the clone keeps that in-memory evidence.
            if (includeCompatibility) copy.PassedConnectionTest = source.PassedConnectionTest;
            return copy;
        }

        internal static LlmRuntimeProfile CloneProfile(LlmRuntimeProfile source)
        {
            return new LlmRuntimeProfile
            {
                ProfileId = source.ProfileId?.Trim() ?? "",
                DisplayName = source.DisplayName ?? "",
                EndpointId = source.EndpointId?.Trim() ?? "",
                ReasoningEffort = source.ReasoningEffort,
                FallbackProfileIds = (source.FallbackProfileIds ?? Array.Empty<string>()).ToArray()
            };
        }
    }
}
