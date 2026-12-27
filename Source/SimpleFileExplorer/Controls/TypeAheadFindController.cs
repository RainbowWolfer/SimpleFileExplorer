using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public readonly record struct TypeAheadMatchResult(
	bool WasHandled,
	bool Cleared,
	bool HasMatch,
	int MatchedIndex,
	TextHighlightSpan MatchedSpan
);

/// <summary>
/// 共享打字跳转与高亮状态控制器（1.5 秒自动消退、前缀优先 + 包含回退、同首字母循环跳转、退格回删一字）。
/// </summary>
public sealed class TypeAheadFindController : IDisposable {
	public const int DefaultTimeoutMilliseconds = 1500;

	private readonly StringBuilder buffer = new();
	private readonly DispatcherTimer? timeoutTimer;
	private bool isDisposed;

	public bool IsActive => buffer.Length > 0;

	public string Query { get; private set; } = string.Empty;

	public bool HasMatch { get; private set; }

	public int MatchedIndex { get; private set; } = -1;

	public TextHighlightSpan MatchedSpan { get; private set; }

	public event Action? StateChanged;

	public TypeAheadFindController(int timeoutMilliseconds = DefaultTimeoutMilliseconds, bool enableTimer = true) {
		if (enableTimer && Application.Current?.Dispatcher is Dispatcher dispatcher) {
			timeoutTimer = new DispatcherTimer(
				TimeSpan.FromMilliseconds(Math.Max(200, timeoutMilliseconds)),
				DispatcherPriority.Normal,
				OnTimeoutTick,
				dispatcher
			);
			timeoutTimer.Stop();
		}
	}

	public TypeAheadMatchResult HandleTextInput(
		string text,
		int itemCount,
		int currentFocusedIndex,
		Func<int, string> getName,
		Func<int, bool>? isEligible = null
	) {
		if (string.IsNullOrEmpty(text) || char.IsControl(text[0]) || itemCount <= 0) {
			return new TypeAheadMatchResult(WasHandled: false, Cleared: false, HasMatch: false, MatchedIndex: -1, MatchedSpan: default);
		}

		bool isSingleRepeatCycle = text.Length == 1
			&& buffer.Length == 1
			&& char.ToUpperInvariant(text[0]) == char.ToUpperInvariant(buffer[0])
			&& HasMatch
			&& MatchedIndex == currentFocusedIndex;

		if (!isSingleRepeatCycle) {
			_ = buffer.Append(text);
		}

		Query = buffer.ToString();

		int prefixStart = Query.Length == 1 && currentFocusedIndex >= 0
			? (currentFocusedIndex + 1) % itemCount
			: Math.Max(0, currentFocusedIndex);
		int containsStart = isSingleRepeatCycle && currentFocusedIndex >= 0
			? (currentFocusedIndex + 1) % itemCount
			: Math.Max(0, currentFocusedIndex);

		bool found = TryFindMatch(Query, itemCount, prefixStart, containsStart, getName, isEligible, out int foundIdx, out TextHighlightSpan foundSpan);
		HasMatch = found;
		MatchedIndex = found ? foundIdx : -1;
		MatchedSpan = found ? foundSpan : default;
		RestartTimer();
		StateChanged?.Invoke();

		return new TypeAheadMatchResult(WasHandled: true, Cleared: false, HasMatch: found, MatchedIndex: MatchedIndex, MatchedSpan: MatchedSpan);
	}

	public TypeAheadMatchResult HandleBackspace(
		int itemCount,
		int currentFocusedIndex,
		Func<int, string> getName,
		Func<int, bool>? isEligible = null
	) {
		if (!IsActive) {
			return new TypeAheadMatchResult(WasHandled: false, Cleared: false, HasMatch: false, MatchedIndex: -1, MatchedSpan: default);
		}

		buffer.Length -= 1;
		if (buffer.Length == 0) {
			Clear();
			return new TypeAheadMatchResult(WasHandled: true, Cleared: true, HasMatch: false, MatchedIndex: -1, MatchedSpan: default);
		}

		Query = buffer.ToString();
		int startIdx = itemCount > 0 ? Math.Max(0, Math.Min(currentFocusedIndex, itemCount - 1)) : 0;
		int foundIdx = -1;
		TextHighlightSpan foundSpan = default;
		bool found = itemCount > 0 && TryFindMatch(Query, itemCount, startIdx, startIdx, getName, isEligible, out foundIdx, out foundSpan);
		HasMatch = found;
		MatchedIndex = found ? foundIdx : -1;
		MatchedSpan = found ? foundSpan : default;
		RestartTimer();
		StateChanged?.Invoke();

		return new TypeAheadMatchResult(WasHandled: true, Cleared: false, HasMatch: found, MatchedIndex: MatchedIndex, MatchedSpan: MatchedSpan);
	}

	public void Clear() {
		timeoutTimer?.Stop();
		if (buffer.Length == 0 && !HasMatch && MatchedIndex < 0 && Query.Length == 0) {
			return;
		}
		_ = buffer.Clear();
		Query = string.Empty;
		HasMatch = false;
		MatchedIndex = -1;
		MatchedSpan = default;
		StateChanged?.Invoke();
	}

	private static bool TryFindMatch(
		string query,
		int itemCount,
		int prefixStart,
		int containsStart,
		Func<int, string> getName,
		Func<int, bool>? isEligible,
		out int matchedIndex,
		out TextHighlightSpan matchedSpan
	) {
		matchedIndex = -1;
		matchedSpan = default;
		if (itemCount <= 0 || query.Length == 0) {
			return false;
		}

		// 第一轮：前缀匹配优先
		int normPrefixStart = ((prefixStart % itemCount) + itemCount) % itemCount;
		for (int offset = 0; offset < itemCount; offset++) {
			int idx = (normPrefixStart + offset) % itemCount;
			if (isEligible is not null && !isEligible(idx)) {
				continue;
			}
			string name = getName(idx);
			if (!string.IsNullOrEmpty(name) && name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) {
				matchedIndex = idx;
				matchedSpan = new TextHighlightSpan(0, query.Length);
				return true;
			}
		}

		// 第二轮：无前缀命中时回退到包含匹配
		int normContainsStart = ((containsStart % itemCount) + itemCount) % itemCount;
		for (int offset = 0; offset < itemCount; offset++) {
			int idx = (normContainsStart + offset) % itemCount;
			if (isEligible is not null && !isEligible(idx)) {
				continue;
			}
			string name = getName(idx);
			if (!string.IsNullOrEmpty(name)) {
				int pos = name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
				if (pos >= 0) {
					matchedIndex = idx;
					matchedSpan = new TextHighlightSpan(pos, query.Length);
					return true;
				}
			}
		}

		return false;
	}

	private void OnTimeoutTick(object? sender, EventArgs e) {
		timeoutTimer?.Stop();
		if (!isDisposed) {
			Clear();
		}
	}

	private void RestartTimer() {
		if (timeoutTimer is null || isDisposed) {
			return;
		}
		timeoutTimer.Stop();
		timeoutTimer.Start();
	}

	public void Dispose() {
		if (isDisposed) {
			return;
		}
		isDisposed = true;
		timeoutTimer?.Stop();
	}
}
