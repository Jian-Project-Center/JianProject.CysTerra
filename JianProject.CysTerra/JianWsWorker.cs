using Cryville.EEW.ComponentModel;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cryville.EEW;

namespace JianProject.CysTerra {
	public sealed class JianWsWorker : WebSocketWorker, ISourceWorker, IHistorySourceWorker, IPropertiesHolder {
		static readonly string[] ListResponseTypes = {
			"cenclist_response", "cwalist_response", "jmalist_response", "hkolist_response",
		};

		readonly string _credential;
		readonly Action<string>? _saveRefresh;
		readonly JianEndpointMode _mode;
		readonly Dictionary<string, string> _seen = new();
		readonly object _historyGate = new();
		readonly Dictionary<string, IHistoricalEventHolder> _historyByUnit = new(StringComparer.Ordinal);
		readonly HashSet<string> _pendingListTypes = new(StringComparer.Ordinal);
		ISet<JianSource> _filter = JianSources.DefaultAll();
		// Fan Studio /all 首包为 initial 快照；本站 /all 首包为 type=all。连接后第一帧业务数据整帧丢弃（只记指纹，不进卡片/TTS）。
		bool _dropFirstBusiness = true;
		bool _historyEmitted;

		public JianWsWorker(Uri uri, string credential, JianEndpointMode mode, Action<string>? saveRefresh) : base(uri) {
			_credential = credential;
			_saveRefresh = saveRefresh;
			_mode = mode;
		}

		[Obsolete("Filter is always whitelist.")]
		[Browsable(false)]
		public bool IsFilterWhitelist { get; set; }

		[LocalizableDisplayName("PNFilter")]
		[LocalizableDescription("PDFilter")]
		[SuppressMessage("Usage", "CA2227", Justification = "Component property")]
		public ISet<JianSource> Filter {
			get => _filter;
			set => _filter = value ?? new HashSet<JianSource>();
		}

		public IEnumerable<PropertyDescriptor> GetProperties() =>
			TypeDescriptor.GetProperties(this).OfType<PropertyDescriptor>().Where(p => p.IsBrowsable && !p.IsReadOnly);

		protected override Uri GetUri() {
			var host = JianEndpoint.ActiveHost(_mode);
			var rewritten = JianEndpoint.Rewrite(InitialUri, _mode);
			var key = JianAuth.AccessFor(_credential, _saveRefresh, host);
			return WithKey(rewritten, key);
		}

		public string? GetName([NotNull] ref CultureInfo? culture) => SharedResources.SourceName(ref culture);

		public event Handler<object?>? Received;
		public event Handler<Heartbeat>? Heartbeat;
		public event Handler<Exception>? ErrorEmitted;
		public event AsyncHandler<IEnumerable<IHistoricalEventHolder>>? HistoryReceived;

		protected override async Task OnConnected(CancellationToken cancellationToken) {
			_dropFirstBusiness = true;
			lock (_historyGate) {
				_historyEmitted = false;
				_historyByUnit.Clear();
				_pendingListTypes.Clear();
				foreach (var t in ListResponseTypes) {
					_pendingListTypes.Add(t);
				}
			}
			JianEndpoint.NoteSuccess(_mode);
			_ = WatchHistoryDeadlineAsync(cancellationToken);
			var payload = Encoding.UTF8.GetBytes("alllist");
			await SendAsync(payload, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(true);
		}

		protected override async Task Handle(Stream stream, WebSocketMessageType messageType, CancellationToken cancellationToken) {
			if (messageType != WebSocketMessageType.Text) {
				return;
			}
			try {
				using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(true);
				var root = doc.RootElement;
				var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
					? typeEl.GetString()
					: null;

				if (type != null && type.EndsWith("list_response", StringComparison.Ordinal)) {
					await HandleListResponseAsync(root, type, cancellationToken).ConfigureAwait(true);
					return;
				}

				var events = JianParser.Parse(root, Accept).ToList();
				if (events.Count == 0) {
					return;
				}
				// Fan Studio: initial；本站: type=all 快照 + 连接后首帧：默认不播 TTS。
				// 未过期/未解除的海啸仍灌列表与地图（IsCatchUp），避免重连后空白。
				var silent = _dropFirstBusiness
					|| string.Equals(type, "all", StringComparison.Ordinal)
					|| string.Equals(type, "initial", StringComparison.Ordinal);
				if (silent) {
					_dropFirstBusiness = false;
					foreach (var evt in events) {
						_seen[evt.UnitId] = evt.Fingerprint;
						AddHistoryHolder(evt);
						if (!ShouldCatchUp(evt)) {
							continue;
						}
						evt.IsCatchUp = true;
						Received?.Invoke(this, evt);
					}
					return;
				}
				foreach (var evt in events) {
					if (_seen.TryGetValue(evt.UnitId, out var prev) && prev == evt.Fingerprint) {
						continue;
					}
					_seen[evt.UnitId] = evt.Fingerprint;
					Received?.Invoke(this, evt);
				}
			}
			catch (JsonException ex) {
				ErrorEmitted?.Invoke(this, ex);
			}
		}

		async Task HandleListResponseAsync(JsonElement root, string type, CancellationToken cancellationToken) {
			var events = JianParser.Parse(root, Accept).ToList();
			foreach (var evt in events) {
				_seen[evt.UnitId] = evt.Fingerprint;
				AddHistoryHolder(evt);
			}
			bool ready;
			lock (_historyGate) {
				_pendingListTypes.Remove(type);
				ready = _pendingListTypes.Count == 0;
			}
			if (ready) {
				await EmitHistoryOnceAsync(cancellationToken).ConfigureAwait(true);
			}
		}

		void AddHistoryHolder(JianEvent evt) {
			lock (_historyGate) {
				if (_historyEmitted) {
					return;
				}
				evt.IsCatchUp = true;
				DateTimeOffset? time = evt.OriginUtc is DateTime o
					? new DateTimeOffset(DateTime.SpecifyKind(o, DateTimeKind.Utc))
					: null;
				_historyByUnit[evt.UnitId] = new HistoricalEventHolder(evt, time);
			}
		}

		async Task WatchHistoryDeadlineAsync(CancellationToken cancellationToken) {
			try {
				await Task.Delay(TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(true);
				await EmitHistoryOnceAsync(cancellationToken).ConfigureAwait(true);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				// 连接结束
			}
		}

		async Task EmitHistoryOnceAsync(CancellationToken cancellationToken) {
			List<IHistoricalEventHolder> holders;
			lock (_historyGate) {
				if (_historyEmitted) {
					return;
				}
				_historyEmitted = true;
				_pendingListTypes.Clear();
				holders = new List<IHistoricalEventHolder>(_historyByUnit.Values);
				_historyByUnit.Clear();
			}
			if (HistoryReceived is { } handler) {
				await handler.InvokeAndWaitAllAsync(this, holders, cancellationToken).ConfigureAwait(true);
			}
		}

		bool Accept(string agency) => JianSources.Allows(_filter, agency);

		/// <summary>海啸：未解除，且无截止或截止仍在未来 → 快照灌库。</summary>
		static bool ShouldCatchUp(JianEvent e) {
			if (e.Kind != JianKind.Tsunami || e.IsCancel) {
				return false;
			}
			if (!JianTestFlags.IgnoreTsunamiExpire && e.ExpireUtc is DateTime exp && exp <= DateTime.UtcNow) {
				return false;
			}
			return true;
		}

		static Uri WithKey(Uri uri, string key) {
			var builder = new UriBuilder(uri);
			var query = builder.Query;
			if (query.StartsWith("?", StringComparison.Ordinal)) {
				query = query.Substring(1);
			}
			var parts = new List<string>();
			if (query.Length > 0) {
				foreach (var part in query.Split('&')) {
					if (part.Length == 0 || part.StartsWith("key=", StringComparison.Ordinal)) {
						continue;
					}
					parts.Add(part);
				}
			}
			parts.Add("key=" + Uri.EscapeDataString(key));
			builder.Query = string.Join("&", parts);
			return builder.Uri;
		}

		protected override void OnHeartbeat() => Heartbeat?.Invoke(this, Cryville.EEW.Heartbeat.Instance);

		protected override void OnError(Exception ex) {
			// WebSocketWorker 无内置切服；按官方建议仅在网络异常上累计，短时间多次后切换下次 GetUri 主机。
			if (_mode == JianEndpointMode.Auto && IsNetworkError(ex)) {
				JianEndpoint.NoteNetworkFailure(_mode);
			}
			ErrorEmitted?.Invoke(this, ex);
		}

		static bool IsNetworkError(Exception? ex) {
			for (var e = ex; e != null; e = e.InnerException) {
				if (e is SourceWorkerNetworkException) {
					return true;
				}
				if (e is AggregateException agg) {
					foreach (var inner in agg.InnerExceptions) {
						if (IsNetworkError(inner)) {
							return true;
						}
					}
				}
			}
			return false;
		}
	}
}
