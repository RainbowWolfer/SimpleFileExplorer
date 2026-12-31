using RW.Icons;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SimpleFileExplorer.Controls;

public enum QuickJumpItemKind : byte {
	OpenTab = 0,
	QuickAccess = 1,
	RecentLocation = 2,
	Workspace = 3,
	Command = 4,
}

public sealed record QuickJumpItem(
	QuickJumpItemKind Kind,
	string Title,
	string Subtitle,
	string CategoryLabel,
	IconNameEnum Icon,
	string? ShortcutText,
	Action<bool> Execute,
	int BasePriority = 0,
	string? ExtraKeywords = null
);

/// <summary>
/// 纯静态模糊打分与过滤引擎（支持空格多词、前缀加权、子串加权、子序列缩写匹配与 `>` 仅命令模式）。
/// </summary>
public static class QuickJumpSearchEngine {
	public static List<QuickJumpItem> FilterAndRank(IReadOnlyList<QuickJumpItem> allItems, string? rawQuery, int maxResults = 40) {
		string query = (rawQuery ?? string.Empty).Trim();
		bool commandsOnly = false;
		if (query.StartsWith('>')) {
			commandsOnly = true;
			query = query[1..].Trim();
		}

		List<(QuickJumpItem Item, int Score, int OriginalIndex)> scored = new(Math.Min(allItems.Count, maxResults));
		string[] tokens = query.Length > 0
			? query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			: [];

		for (int i = 0; i < allItems.Count; i++) {
			QuickJumpItem item = allItems[i];
			if (commandsOnly && item.Kind != QuickJumpItemKind.Command) {
				continue;
			}

			if (tokens.Length == 0) {
				scored.Add((item, 1000 + item.BasePriority - i, i));
				continue;
			}

			int totalScore = item.BasePriority;
			bool matchedAll = true;
			for (int t = 0; t < tokens.Length; t++) {
				int tokScore = ScoreTokenAgainstItem(item, tokens[t]);
				if (tokScore < 0) {
					matchedAll = false;
					break;
				}
				totalScore += tokScore;
			}

			if (matchedAll) {
				scored.Add((item, totalScore, i));
			}
		}

		scored.Sort(static (a, b) => {
			int cmp = b.Score.CompareTo(a.Score);
			return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
		});

		int take = Math.Min(scored.Count, Math.Max(1, maxResults));
		List<QuickJumpItem> output = new(take);
		for (int i = 0; i < take; i++) {
			output.Add(scored[i].Item);
		}
		return output;
	}

	private static int ScoreTokenAgainstItem(QuickJumpItem item, string token) {
		int best = ScoreField(item.Title, token, titleBonus: 120);
		int subScore = ScoreField(item.Subtitle, token, titleBonus: 40);
		if (subScore > best) {
			best = subScore;
		}
		if (!string.IsNullOrEmpty(item.CategoryLabel)) {
			int catScore = ScoreField(item.CategoryLabel, token, titleBonus: 20);
			if (catScore > best) {
				best = catScore;
			}
		}
		if (!string.IsNullOrEmpty(item.ExtraKeywords)) {
			int kwScore = ScoreField(item.ExtraKeywords, token, titleBonus: 10);
			if (kwScore > best) {
				best = kwScore;
			}
		}
		return best;
	}

	private static int ScoreField(string text, string token, int titleBonus) {
		if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) {
			return -1;
		}

		int idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
		if (idx == 0) {
			return 200 + titleBonus - Math.Min(text.Length, 40);
		}
		if (idx > 0) {
			bool wordStart = text[idx - 1] is ' ' or '\\' or '/' or '-' or '_' or '.';
			return (wordStart ? 150 : 100) + titleBonus - Math.Min(idx, 40);
		}

		// 紧凑子序列匹配（如 "sfe" -> "SimpleFileExplorer"）
		int ti = 0;
		int streak = 0;
		int bonus = 0;
		for (int si = 0; si < text.Length && ti < token.Length; si++) {
			if (char.ToUpperInvariant(text[si]) == char.ToUpperInvariant(token[ti])) {
				streak++;
				bool boundary = si == 0
					|| char.IsUpper(text[si])
					|| text[si - 1] is ' ' or '\\' or '/' or '-' or '_' or '.';
				bonus += (boundary ? 12 : 4) + (streak * 2);
				ti++;
			} else {
				streak = 0;
			}
		}

		return ti == token.Length ? 30 + (titleBonus / 2) + bonus : -1;
	}
}

public partial class QuickJumpOverlay : UserControl {
	private IReadOnlyList<QuickJumpItem> sourceItems = [];
	private List<QuickJumpItem> filteredItems = [];

	public event Action? Closed;

	public bool IsOpen => Visibility == Visibility.Visible;

	public QuickJumpOverlay() {
		InitializeComponent();
	}

	public void Open(IReadOnlyList<QuickJumpItem> items, string initialQuery = "") {
		sourceItems = items ?? [];
		QueryTextBox.Text = initialQuery;
		RefreshFilteredList();
		Visibility = Visibility.Visible;

		_ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => {
			_ = QueryTextBox.Focus();
			Keyboard.Focus(QueryTextBox);
			QueryTextBox.CaretIndex = QueryTextBox.Text.Length;
		});
	}

	public void Close(bool notifyClosed = true) {
		if (Visibility != Visibility.Visible) {
			return;
		}
		Visibility = Visibility.Collapsed;
		sourceItems = [];
		filteredItems = [];
		ResultsListBox.ItemsSource = null;
		if (notifyClosed) {
			Closed?.Invoke();
		}
	}

	private void RefreshFilteredList() {
		string query = QueryTextBox.Text ?? string.Empty;
		QueryPlaceholderText.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

		filteredItems = QuickJumpSearchEngine.FilterAndRank(sourceItems, query, maxResults: 45);
		ResultsListBox.ItemsSource = filteredItems;
		MatchCountText.Text = $"{filteredItems.Count}";

		if (filteredItems.Count > 0) {
			ResultsListBox.SelectedIndex = 0;
			ResultsListBox.ScrollIntoView(filteredItems[0]);
		} else {
			ResultsListBox.SelectedIndex = -1;
		}
	}

	private void ExecuteItem(QuickJumpItem? item, bool openInNewTab) {
		if (item is null) {
			return;
		}
		Close(notifyClosed: true);
		item.Execute(openInNewTab);
	}

	private void QueryTextBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshFilteredList();

	/// <summary>
	/// 统一处理浮层打开期间的键盘导航（上下方向键、翻页键、回车、Esc 与 Tab），
	/// 即使键盘焦点因滚动条点击等短暂离开输入框也能可靠响应。
	/// </summary>
	public bool HandleNavigationKeyDown(KeyEventArgs e) {
		if (!IsOpen) {
			return false;
		}

		Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
		ModifierKeys mods = Keyboard.Modifiers;

		if (actualKey == Key.Escape) {
			Close(notifyClosed: true);
			e.Handled = true;
			return true;
		}

		if (actualKey == Key.Down || (actualKey == Key.Tab && mods == ModifierKeys.None)) {
			MoveSelectionBy(+1, wrap: true);
			e.Handled = true;
			return true;
		}

		if (actualKey == Key.Up || (actualKey == Key.Tab && mods == ModifierKeys.Shift)) {
			MoveSelectionBy(-1, wrap: true);
			e.Handled = true;
			return true;
		}

		if (actualKey == Key.PageDown) {
			MoveSelectionBy(+8, wrap: false);
			e.Handled = true;
			return true;
		}

		if (actualKey == Key.PageUp) {
			MoveSelectionBy(-8, wrap: false);
			e.Handled = true;
			return true;
		}

		if (actualKey == Key.Enter) {
			if (ResultsListBox.SelectedItem is QuickJumpItem selected) {
				bool newTab = (mods & ModifierKeys.Control) != 0;
				ExecuteItem(selected, openInNewTab: newTab);
			}
			e.Handled = true;
			return true;
		}

		return false;
	}

	private void MoveSelectionBy(int delta, bool wrap) {
		int count = filteredItems.Count;
		if (count <= 0) {
			return;
		}

		int current = ResultsListBox.SelectedIndex;
		int target;
		if (current < 0 || current >= count) {
			target = delta >= 0 ? 0 : count - 1;
		} else if (wrap) {
			target = (current + delta) % count;
			if (target < 0) {
				target += count;
			}
		} else {
			target = Math.Clamp(current + delta, 0, count - 1);
		}

		ResultsListBox.SelectedIndex = target;
		ResultsListBox.ScrollIntoView(filteredItems[target]);
	}

	private void QueryTextBox_PreviewKeyDown(object sender, KeyEventArgs e) => _ = HandleNavigationKeyDown(e);

	private void ResultsListBox_PreviewMouseUp(object sender, MouseButtonEventArgs e) {
		if (e.ChangedButton is not (MouseButton.Left or MouseButton.Middle)) {
			return;
		}
		DependencyObject? src = e.OriginalSource as DependencyObject;
		ListBoxItem? row = RW.Common.WPF.Helpers.ViewHelper.FindVisualParent<ListBoxItem>(src);
		if (row?.DataContext is QuickJumpItem item) {
			bool newTab = e.ChangedButton == MouseButton.Middle || (Keyboard.Modifiers & ModifierKeys.Control) != 0;
			e.Handled = true;
			ExecuteItem(item, openInNewTab: newTab);
		}
	}

	private void BackdropGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		Close(notifyClosed: true);
		e.Handled = true;
	}

	private void PaletteCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
}
