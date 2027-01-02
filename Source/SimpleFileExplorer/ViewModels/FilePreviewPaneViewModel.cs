using SimpleFileExplorer.Framework.Mvvm;
using RW.Icons;
using SimpleFileExplorer.Controls;
using SimpleFileExplorer.Framework.Enums;
using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimpleFileExplorer.ViewModels;

public sealed record PreviewMetaChip(
	IconNameEnum Icon,
	string Text,
	string Tooltip,
	bool IsMonospace = false
);

internal sealed class PreviewKeyValueLayoutRowViewModel {
	public PreviewKeyValueItem Left { get; }
	public PreviewKeyValueItem? Right { get; }
	public bool IsTwoColumn { get; }

	public Visibility SingleColumnVisibility => IsTwoColumn ? Visibility.Collapsed : Visibility.Visible;
	public Visibility TwoColumnVisibility => IsTwoColumn ? Visibility.Visible : Visibility.Collapsed;
	public Visibility RightColumnVisibility => Right is not null ? Visibility.Visible : Visibility.Collapsed;

	public PreviewKeyValueLayoutRowViewModel(PreviewKeyValueItem left, PreviewKeyValueItem? right, bool isTwoColumn) {
		Left = left;
		Right = right;
		IsTwoColumn = isTwoColumn;
	}
}

internal sealed class MarkdownBlockItemViewModel {
	public MarkdownPreviewBlock Block { get; }

	public string Text => Block.Text;

	public string CodeLanguageId { get; }

	public Visibility H1Visibility => Block.Kind == MarkdownBlockKind.Heading1 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility H2Visibility => Block.Kind == MarkdownBlockKind.Heading2 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility H3Visibility => Block.Kind == MarkdownBlockKind.Heading3 ? Visibility.Visible : Visibility.Collapsed;
	public Visibility ParagraphVisibility => Block.Kind is MarkdownBlockKind.Paragraph or MarkdownBlockKind.BulletItem ? Visibility.Visible : Visibility.Collapsed;
	public Visibility QuoteVisibility => Block.Kind == MarkdownBlockKind.Quote ? Visibility.Visible : Visibility.Collapsed;
	public Visibility CodeVisibility => Block.Kind == MarkdownBlockKind.CodeBlock ? Visibility.Visible : Visibility.Collapsed;

	public MarkdownBlockItemViewModel(MarkdownPreviewBlock block) {
		Block = block;
		CodeLanguageId = block.Kind == MarkdownBlockKind.CodeBlock && !string.IsNullOrWhiteSpace(block.LanguageTag)
			? SyntaxHighlightingEngine.Instance.ResolveLanguageByIdOrAlias(block.LanguageTag).Id
			: "plaintext";
	}
}

internal sealed class PluginDockTabItemViewModel : BindableBase {
	public PluginDockPanelDescriptor Descriptor { get; }
	public string Title => Descriptor.Title;
	public string PanelId => Descriptor.PanelId;
	public bool IsActive { get; set => SetProperty(ref field, value, nameof(IsActive)); }

	public PluginDockTabItemViewModel(PluginDockPanelDescriptor descriptor) => Descriptor = descriptor;
}

internal sealed class FilePreviewPaneViewModel : BindableBase, IDisposable {
	private const int RapidSwitchWindowMs = 180;
	private const int RapidSwitchDebounceMs = 75;
	private const int MarqueeSwitchDebounceMs = 160;

	private CancellationTokenSource? loadCts;
	private System.Windows.Threading.DispatcherTimer? rapidSwitchDebounceTimer;
	private long lastTargetUpdateTickMs = -1000;
	private FileEntry? pendingOrCurrentEntry;
	private string? activeSnapshotFullPath;
	private bool hasPendingEntry;
	private bool preferGitPageWhenAvailable;
	private Action? requestCloseCallback;
	private Action? requestDockPositionToggleCallback;
	private Action<string>? statusNotificationCallback;

	public GitInspectorSubPaneViewModel GitSubPane { get; } = new();

	public ObservableCollection<PluginDockTabItemViewModel> PluginDockPages { get; } = [];

	public string? ActivePluginDockPanelId { get; private set => SetProperty(ref field, value, nameof(ActivePluginDockPanelId)); }

	public UIElement? ActivePluginDockContent { get; private set => SetProperty(ref field, value, nameof(ActivePluginDockContent)); }

	public UIElement? ActivePluginPreviewView { get; private set => SetProperty(ref field, value, nameof(ActivePluginPreviewView)); }

	public Visibility PluginCustomPreviewVisibility =>
		ActiveKind == FilePreviewKind.PluginCustomView ? Visibility.Visible : Visibility.Collapsed;

	public InspectorDockPage ActiveDockPage {
		get => GetProperty(() => ActiveDockPage);
		set {
			InspectorDockPage resolved = IsFloatingQuickLookMode ? InspectorDockPage.Preview : value;
			if (SetProperty(() => ActiveDockPage, resolved)) {
				if (resolved == InspectorDockPage.Git) {
					preferGitPageWhenAvailable = true;
					ActivePluginDockPanelId = null;
					if (IsOpen && GitSubPane.IsRepository) {
						_ = GitSubPane.RefreshAsync();
					}
				} else if (resolved == InspectorDockPage.Preview) {
					ActivePluginDockPanelId = null;
					if (IsGitDockTabAvailable) {
						preferGitPageWhenAvailable = false;
					}
				}
				SyncPluginDockTabActiveFlags();
				RaiseDockPageProperties();
			}
		}
	}

	public void SelectPluginDockPanel(PluginDockTabItemViewModel? item) {
		if (item is null || IsFloatingQuickLookMode) {
			return;
		}
		ActivePluginDockPanelId = item.PanelId;
		try {
			ActivePluginDockContent = item.Descriptor.CreateViewOnUiThread();
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			PluginManagerService.Instance.NotifyPluginUiFault(item.Descriptor.PluginId, "DockPanelView", ex);
			ActivePluginDockContent = new System.Windows.Controls.TextBlock {
				Text = LocalizationManager.FormatText(AppStrings.PreviewPane_PluginSubPaneFailedFormat, ex.Message),
				Margin = new Thickness(16),
				FontSize = 12,
				TextWrapping = TextWrapping.Wrap,
			};
		}
		ActiveDockPage = InspectorDockPage.Plugin;
		SyncPluginDockTabActiveFlags();
		RaiseDockPageProperties();
	}

	public void RefreshPluginDockPages() {
		IReadOnlyList<PluginDockPanelDescriptor> descriptors = PluginManagerService.Instance.GetDockPanels();
		PluginDockPages.Clear();
		foreach (PluginDockPanelDescriptor d in descriptors) {
			PluginDockPages.Add(new PluginDockTabItemViewModel(d));
		}

		if (ActiveDockPage == InspectorDockPage.Plugin) {
			PluginDockTabItemViewModel? match = null;
			foreach (PluginDockTabItemViewModel item in PluginDockPages) {
				if (string.Equals(item.PanelId, ActivePluginDockPanelId, StringComparison.OrdinalIgnoreCase)) {
					match = item;
					break;
				}
			}
			if (match is null) {
				ActivePluginDockPanelId = null;
				ActivePluginDockContent = null;
				ActiveDockPage = InspectorDockPage.Preview;
			}
		}
		SyncPluginDockTabActiveFlags();
		RaiseDockPageProperties();
	}

	private void SyncPluginDockTabActiveFlags() {
		foreach (PluginDockTabItemViewModel item in PluginDockPages) {
			item.IsActive = ActiveDockPage == InspectorDockPage.Plugin
				&& string.Equals(item.PanelId, ActivePluginDockPanelId, StringComparison.OrdinalIgnoreCase);
		}
	}

	public bool IsGitDockTabAvailable {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsGitDockTabAvailable))) {
				RaiseDockPageProperties();
			}
		}
	}

	public NonGitDockBehavior NonGitBehavior {
		get => AppSettingsService.Instance.Model.NonGitDockBehavior;
	}

	public bool IsPreviewDockPageActive => IsFloatingQuickLookMode || ActiveDockPage == InspectorDockPage.Preview;
	public bool IsGitDockPageActive => !IsFloatingQuickLookMode && ActiveDockPage == InspectorDockPage.Git;
	public bool IsPluginDockPageActive => !IsFloatingQuickLookMode && ActiveDockPage == InspectorDockPage.Plugin;

	public Visibility DockTabBarVisibility =>
		!IsFloatingQuickLookMode && IsBottomDocked && (IsGitDockTabAvailable || PluginDockPages.Count > 0)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility DockDropdownSwitcherVisibility =>
		!IsFloatingQuickLookMode && !IsBottomDocked && (IsGitDockTabAvailable || PluginDockPages.Count > 0)
			? Visibility.Visible
			: Visibility.Collapsed;

	public string DockDropdownSwitcherLabel {
		get {
			if (ActiveDockPage == InspectorDockPage.Git) {
				return GitSubPane.HasChangesBadge ? $"Git {GitSubPane.ChangedBadgeText}" : "Git";
			}
			if (ActiveDockPage == InspectorDockPage.Plugin) {
				foreach (PluginDockTabItemViewModel item in PluginDockPages) {
					if (item.IsActive) {
						return item.Title;
					}
				}
				return AppStrings.PreviewPane_Plugin;
			}
			return AppStrings.PreviewPane_Title;
		}
	}

	public string DockDropdownSwitcherTitle {
		get {
			if (ActiveDockPage == InspectorDockPage.Git) {
				return "Git";
			}
			if (ActiveDockPage == InspectorDockPage.Plugin) {
				foreach (PluginDockTabItemViewModel item in PluginDockPages) {
					if (item.IsActive) {
						return item.Title;
					}
				}
				return AppStrings.PreviewPane_Plugin;
			}
			return AppStrings.PreviewPane_Title;
		}
	}

	public IconNameEnum DockDropdownSwitcherIcon =>
		ActiveDockPage switch {
			InspectorDockPage.Git => IconNameEnum.Branch_Regular,
			InspectorDockPage.Plugin => IconNameEnum.Apps_Regular,
			_ => IconNameEnum.Eye_Regular,
		};

	public Visibility DockDropdownGitBadgeVisibility =>
		IsGitDockPageActive && GitSubPane.HasChangesBadge ? Visibility.Visible : Visibility.Collapsed;

	private bool HasDockPageSwitcherVisible =>
		DockTabBarVisibility == Visibility.Visible || DockDropdownSwitcherVisibility == Visibility.Visible;

	private bool HasActivePreviewTarget =>
		ActiveKind != FilePreviewKind.None || hasPendingEntry;

	public Visibility HeaderSwitcherDividerVisibility =>
		IsPreviewDockPageActive && HasDockPageSwitcherVisible && HasActivePreviewTarget
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility PreviewPageBodyVisibility => IsPreviewDockPageActive ? Visibility.Visible : Visibility.Collapsed;
	public Visibility GitPageBodyVisibility => IsGitDockPageActive ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PluginDockPageBodyVisibility => IsPluginDockPageActive ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PreviewHeaderToolsVisibility => IsPreviewDockPageActive ? Visibility.Visible : Visibility.Collapsed;
	public Visibility GitHeaderToolsVisibility => IsGitDockPageActive ? Visibility.Visible : Visibility.Collapsed;
	public Visibility PreviewHeaderTitleVisibility =>
		IsPreviewDockPageActive && (!HasDockPageSwitcherVisible || HasActivePreviewTarget)
			? Visibility.Visible
			: Visibility.Collapsed;

	private void RaiseDockPageProperties() {
		RaisePropertyChanged(nameof(IsPreviewDockPageActive));
		RaisePropertyChanged(nameof(IsGitDockPageActive));
		RaisePropertyChanged(nameof(IsPluginDockPageActive));
		RaisePropertyChanged(nameof(DockTabBarVisibility));
		RaisePropertyChanged(nameof(DockDropdownSwitcherVisibility));
		RaisePropertyChanged(nameof(DockDropdownSwitcherLabel));
		RaisePropertyChanged(nameof(DockDropdownSwitcherTitle));
		RaisePropertyChanged(nameof(DockDropdownSwitcherIcon));
		RaisePropertyChanged(nameof(DockDropdownGitBadgeVisibility));
		RaisePropertyChanged(nameof(HeaderSwitcherDividerVisibility));
		RaisePropertyChanged(nameof(PreviewPageBodyVisibility));
		RaisePropertyChanged(nameof(GitPageBodyVisibility));
		RaisePropertyChanged(nameof(PluginDockPageBodyVisibility));
		RaisePropertyChanged(nameof(PreviewHeaderToolsVisibility));
		RaisePropertyChanged(nameof(GitHeaderToolsVisibility));
		RaisePropertyChanged(nameof(PreviewHeaderTitleVisibility));
		RaisePropertyChanged(nameof(StackedSubtitleVisibility));
	}

	public void UpdateWorkspaceGitContext(string? currentLocalDirectoryPath, GitRepositorySnapshot snapshot) {
		NonGitDockBehavior behavior = AppSettingsService.Instance.Model.NonGitDockBehavior;
		bool showGitTab = !IsFloatingQuickLookMode && (snapshot.IsRepository || behavior == NonGitDockBehavior.AlwaysShowWithInit);
		IsGitDockTabAvailable = showGitTab;

		if (snapshot.IsRepository) {
			if (preferGitPageWhenAvailable && ActiveDockPage != InspectorDockPage.Git) {
				ActiveDockPage = InspectorDockPage.Git;
			}
		} else if (!showGitTab && ActiveDockPage == InspectorDockPage.Git) {
			// 自动隐藏但保留 preferGitPageWhenAvailable = true，回到仓库时自动恢复
			if (SetProperty(() => ActiveDockPage, InspectorDockPage.Preview)) {
				RaiseDockPageProperties();
			}
		}

		GitSubPane.UpdateContext(
			currentLocalDirectoryPath,
			snapshot,
			shouldLoadDetails: IsOpen && ActiveDockPage == InspectorDockPage.Git && snapshot.IsRepository
		);
		RaiseDockPageProperties();
	}

	public IDelegateCommand SelectPreviewDockPageCommand => field ??= new DelegateCommand(() => ActiveDockPage = InspectorDockPage.Preview);
	public IDelegateCommand SelectGitDockPageCommand => field ??= new DelegateCommand(() => {
		if (IsGitDockTabAvailable) {
			ActiveDockPage = InspectorDockPage.Git;
		}
	});
	private int currentRequestedHexBytes = FilePreviewService.DefaultBinaryHexPreviewBytes;
	private int currentRequestedTextBytes = FilePreviewService.DefaultTextPreviewBytes;
	private int currentRequestedTextLines = FilePreviewService.DefaultTextPreviewLines;

	public event Action<TabularPreviewData?>? TabularDataChanged;

	public event Action<ImagePreviewData?, bool>? ImageDataChanged;

	public event Action<PreviewImageFitMode>? ImageFitModeRequested;

	public event Action? GifTogglePlayPauseRequested;

	public event Action? GifRewindRequested;

	public Func<BitmapSource?>? ResolveCurrentPreviewBitmapCallback { get; set; }

	public event Action<MediaPreviewData?>? MediaDataChanged;

	public event Action? MediaStopRequested;

	public event Action? RawTextReloaded;

	public bool IsTextWordWrapEnabled {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsTextWordWrapEnabled))) {
				RaisePropertyChanged(nameof(TextCodeWrapping));
				RaisePropertyChanged(nameof(TextCodeHorizontalScrollBarVisibility));
				RaisePropertyChanged(nameof(LineNumbersGutterVisibility));
				RaisePropertyChanged(nameof(TextWordWrapTooltip));
			}
		}
	}

	public TextWrapping TextCodeWrapping => IsTextWordWrapEnabled ? TextWrapping.Wrap : TextWrapping.NoWrap;

	public System.Windows.Controls.ScrollBarVisibility TextCodeHorizontalScrollBarVisibility =>
		IsTextWordWrapEnabled ? System.Windows.Controls.ScrollBarVisibility.Disabled : System.Windows.Controls.ScrollBarVisibility.Auto;

	public Visibility LineNumbersGutterVisibility => IsTextWordWrapEnabled ? Visibility.Collapsed : Visibility.Visible;

	public string TextWordWrapTooltip => IsTextWordWrapEnabled ? AppStrings.PreviewPane_WordWrapOff : AppStrings.PreviewPane_WordWrapOn;

	public void AttachStatusNotificationHandler(Action<string> callback) => statusNotificationCallback = callback;

	public void SyncDefaultWordWrapFromSettings() => IsTextWordWrapEnabled = AppSettingsService.Instance.Model.PreviewTextWordWrap;

	public PreviewPaneDockPosition DockPosition {
		get;
		set {
			if (SetProperty(ref field, value, nameof(DockPosition))) {
				RaisePropertyChanged(nameof(IsBottomDocked));
				RaisePropertyChanged(nameof(DockToggleIcon));
				RaisePropertyChanged(nameof(DockToggleTooltip));
				RaisePropertyChanged(nameof(InlineSubtitleVisibility));
				RaisePropertyChanged(nameof(StackedSubtitleVisibility));
				RaiseDockPageProperties();
				RebuildKeyValueLayoutRows();
			}
		}
	}

	public bool IsBottomDocked => DockPosition == PreviewPaneDockPosition.Bottom;

	public bool IsFloatingQuickLookMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsFloatingQuickLookMode))) {
				RaisePropertyChanged(nameof(DockToggleButtonVisibility));
				RaisePropertyChanged(nameof(ClosePaneButtonVisibility));
				RaiseDockPageProperties();
			}
		}
	}

	public Visibility DockToggleButtonVisibility => IsFloatingQuickLookMode ? Visibility.Collapsed : Visibility.Visible;

	public Visibility ClosePaneButtonVisibility => IsFloatingQuickLookMode ? Visibility.Collapsed : Visibility.Visible;

	public IconNameEnum DockToggleIcon => IsBottomDocked ? IconNameEnum.PanelRight_Regular : IconNameEnum.PanelBottom_Regular;

	public string DockToggleTooltip => IsBottomDocked ? AppStrings.PreviewPane_DockToRight : AppStrings.PreviewPane_DockToBottom;

	public bool IsOpen {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsOpen))) {
				RaisePropertyChanged(nameof(PaneVisibility));
				if (value) {
					if (hasPendingEntry && pendingOrCurrentEntry is FileEntry entry) {
						_ = LoadEntryPreviewAsync(entry);
					}
					if (ActiveDockPage == InspectorDockPage.Git && GitSubPane.IsRepository) {
						_ = GitSubPane.RefreshAsync();
					}
				} else {
					CancelActiveLoad();
					MediaStopRequested?.Invoke();
				}
			}
		}
	}

	public Visibility PaneVisibility => IsOpen ? Visibility.Visible : Visibility.Collapsed;

	public FilePreviewKind ActiveKind {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ActiveKind))) {
				RaiseModeVisibilities();
			}
		}
	}

	public bool ShowRawSourceOverride {
		get;
		set {
			if (SetProperty(ref field, value, nameof(ShowRawSourceOverride))) {
				RaisePropertyChanged(nameof(RawToggleButtonLabel));
				RaisePropertyChanged(nameof(RawToggleButtonIcon));
				RaisePropertyChanged(nameof(RawToggleButtonTooltip));
				RaiseModeVisibilities();
				RawTextReloaded?.Invoke();
			}
		}
	}

	public IconNameEnum HeaderIcon { get; private set => SetProperty(ref field, value, nameof(HeaderIcon)); }

	public Brush HeaderIconBrush { get; private set => SetProperty(ref field, value, nameof(HeaderIconBrush)); }

	public ImageSource? HeaderNativeIcon {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(HeaderNativeIcon))) {
				RaisePropertyChanged(nameof(HeaderNativeIconVisibility));
				RaisePropertyChanged(nameof(HeaderFallbackIconVisibility));
			}
		}
	}

	public Visibility HeaderNativeIconVisibility => HeaderNativeIcon is not null ? Visibility.Visible : Visibility.Collapsed;

	public Visibility HeaderFallbackIconVisibility => HeaderNativeIcon is null ? Visibility.Visible : Visibility.Collapsed;

	public string HeaderTitle { get; private set => SetProperty(ref field, value ?? AppStrings.PreviewPane_Title, nameof(HeaderTitle)); } = AppStrings.PreviewPane_Title;

	public string SubtitleMeta {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(SubtitleMeta))) {
				SubtitleChips = BuildSubtitleMetaChips(value);
				RaisePropertyChanged(nameof(SubtitleChips));
				RaisePropertyChanged(nameof(SubtitleVisibility));
				RaisePropertyChanged(nameof(InlineSubtitleVisibility));
				RaisePropertyChanged(nameof(StackedSubtitleVisibility));
			}
		}
	} = string.Empty;

	public IReadOnlyList<PreviewMetaChip> SubtitleChips { get; private set; } = [];

	private static IReadOnlyList<PreviewMetaChip> BuildSubtitleMetaChips(string? subtitle) {
		if (string.IsNullOrWhiteSpace(subtitle)) {
			return [];
		}

		string[] parts = subtitle.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		List<PreviewMetaChip> chips = new(parts.Length);
		for (int i = 0; i < parts.Length; i++) {
			string part = parts[i];
			if (part.Length == 0) {
				continue;
			}
			(IconNameEnum icon, bool isMono) = ClassifyPreviewMetaSegment(part);
			chips.Add(new PreviewMetaChip(icon, part, part, isMono));
		}
		return chips;
	}

	private static (IconNameEnum Icon, bool IsMonospace) ClassifyPreviewMetaSegment(string segment) {
		if (segment.Contains('×', StringComparison.Ordinal)) {
			return (IconNameEnum.Resize_Regular, true);
		}
		if (segment.Contains("fps", StringComparison.OrdinalIgnoreCase)) {
			return (IconNameEnum.Filmstrip_Regular, true);
		}
		if (segment.Contains("Hz", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("声道", StringComparison.Ordinal)
			|| segment.Contains("立体声", StringComparison.Ordinal)
			|| segment.Contains("单声道", StringComparison.Ordinal)
			|| segment.Contains(" ch", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("Stereo", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("Mono", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("kbps", StringComparison.OrdinalIgnoreCase)) {
			return (IconNameEnum.MusicNote2_Regular, true);
		}
		if (IsClockDurationSegment(segment)) {
			return (IconNameEnum.Clock_Regular, true);
		}
		if (segment.Contains('→', StringComparison.Ordinal)) {
			return (IconNameEnum.HardDrive_Regular, true);
		}
		if (segment is "ZIP" or "7Z" or "RAR" or "TAR" or "TAR.GZ" or "TAR.BZ2" or "TAR.XZ" or "TAR.ZST" or "NUPKG" or "ARCHIVE") {
			return (IconNameEnum.FolderZip_Regular, true);
		}
		if (segment.Contains("加密", StringComparison.Ordinal)
			|| segment.Contains("Encrypted", StringComparison.OrdinalIgnoreCase)) {
			return (IconNameEnum.LockClosed_Regular, false);
		}
		if (segment.EndsWith(" B", StringComparison.Ordinal)
			|| segment.EndsWith(" KB", StringComparison.Ordinal)
			|| segment.EndsWith(" MB", StringComparison.Ordinal)
			|| segment.EndsWith(" GB", StringComparison.Ordinal)
			|| segment.EndsWith(" TB", StringComparison.Ordinal)) {
			return (IconNameEnum.HardDrive_Regular, true);
		}
		if (segment.EndsWith("行", StringComparison.Ordinal)
			|| segment.EndsWith("页", StringComparison.Ordinal)
			|| segment.EndsWith("帧", StringComparison.Ordinal)
			|| segment.EndsWith("列", StringComparison.Ordinal)
			|| segment.EndsWith("文件", StringComparison.Ordinal)
			|| segment.EndsWith("文件夹", StringComparison.Ordinal)
			|| segment.EndsWith("lines", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("line", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("pages", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("page", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("frames", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("frame", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("cols", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("columns", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("files", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("folders", StringComparison.OrdinalIgnoreCase)
			|| segment.EndsWith("items", StringComparison.OrdinalIgnoreCase)) {
			return (IconNameEnum.TextBulletList_Regular, true);
		}
		if (segment.StartsWith("UTF", StringComparison.OrdinalIgnoreCase)
			|| segment.StartsWith("GB", StringComparison.OrdinalIgnoreCase)
			|| segment.StartsWith(".NET", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("H.26", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("HEVC", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("VP9", StringComparison.OrdinalIgnoreCase)
			|| segment.Contains("AV1", StringComparison.OrdinalIgnoreCase)
			|| segment is "CRLF" or "LF" or "CR" or "x64" or "x86" or "ARM64" or "AnyCPU") {
			return (IconNameEnum.Code_Regular, true);
		}
		return (IconNameEnum.Document_Regular, false);
	}

	private static bool IsClockDurationSegment(string segment) {
		int colon = segment.IndexOf(':');
		if (colon <= 0 || colon >= segment.Length - 1) {
			return false;
		}
		for (int i = 0; i < segment.Length; i++) {
			char c = segment[i];
			if (c is (< '0' or > '9') and not ':') {
				return false;
			}
		}
		return true;
	}

	public Visibility SubtitleVisibility =>
		string.IsNullOrEmpty(SubtitleMeta) ? Visibility.Collapsed : Visibility.Visible;

	public Visibility InlineSubtitleVisibility =>
		IsBottomDocked && !string.IsNullOrEmpty(SubtitleMeta) ? Visibility.Visible : Visibility.Collapsed;

	public Visibility StackedSubtitleVisibility =>
		IsPreviewDockPageActive && !IsBottomDocked && !string.IsNullOrEmpty(SubtitleMeta) ? Visibility.Visible : Visibility.Collapsed;

	public string LineNumbersGutter { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(LineNumbersGutter)); } = string.Empty;

	public string RawTextContent { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(RawTextContent)); } = string.Empty;

	public string DetectedSyntaxLanguageId {
		get;
		private set {
			if (SetProperty(ref field, string.IsNullOrWhiteSpace(value) ? "plaintext" : value, nameof(DetectedSyntaxLanguageId))) {
				RaiseSyntaxLanguageProperties();
			}
		}
	} = "plaintext";

	public string? OverrideSyntaxLanguageId {
		get;
		set {
			string? normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (SetProperty(ref field, normalized, nameof(OverrideSyntaxLanguageId))) {
				RaiseSyntaxLanguageProperties();
			}
		}
	}

	public string EffectiveSyntaxLanguageId =>
		!string.IsNullOrWhiteSpace(OverrideSyntaxLanguageId)
			? OverrideSyntaxLanguageId
			: DetectedSyntaxLanguageId;

	public string SyntaxLanguagePillLabel {
		get {
			SyntaxGrammarDefinition g = SyntaxHighlightingEngine.Instance.ResolveLanguageByIdOrAlias(EffectiveSyntaxLanguageId);
			return g.ShortLabel;
		}
	}

	public string SyntaxLanguagePillTooltip {
		get {
			SyntaxGrammarDefinition effective = SyntaxHighlightingEngine.Instance.ResolveLanguageByIdOrAlias(EffectiveSyntaxLanguageId);
			return !string.IsNullOrWhiteSpace(OverrideSyntaxLanguageId)
				? LocalizationManager.FormatText(AppStrings.PreviewPane_SyntaxTooltipManualFormat, effective.DisplayName)
				: LocalizationManager.FormatText(AppStrings.PreviewPane_SyntaxTooltipAutoFormat, effective.DisplayName);
		}
	}

	public Visibility SyntaxLanguageSelectorVisibility =>
		TextCodeViewVisibility == Visibility.Visible
			? Visibility.Visible
			: Visibility.Collapsed;

	private void RaiseSyntaxLanguageProperties() {
		RaisePropertyChanged(nameof(EffectiveSyntaxLanguageId));
		RaisePropertyChanged(nameof(SyntaxLanguagePillLabel));
		RaisePropertyChanged(nameof(SyntaxLanguagePillTooltip));
	}

	public byte[] BinaryHexBytes { get; private set => SetProperty(ref field, value, nameof(BinaryHexBytes)); } = [];

	public string HexSelectionSummary {
		get;
		set {
			if (SetProperty(ref field, value, nameof(HexSelectionSummary))) {
				RaisePropertyChanged(nameof(HexSelectionSummaryVisibility));
				RaisePropertyChanged(nameof(BinaryHexFooterVisibility));
			}
		}
	} = string.Empty;

	public Visibility HexSelectionSummaryVisibility =>
		string.IsNullOrEmpty(HexSelectionSummary) ? Visibility.Collapsed : Visibility.Visible;

	public bool IsTruncated {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsTruncated))) {
				RaiseTruncationProperties();
			}
		}
	}

	public bool CanLoadMore {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(CanLoadMore))) {
				RaiseTruncationProperties();
			}
		}
	}

	public bool IsLoadingMore {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(IsLoadingMore))) {
				RaiseTruncationProperties();
			}
		}
	}

	public long LoadedBytes {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(LoadedBytes))) {
				RaisePropertyChanged(nameof(TruncationProgressText));
			}
		}
	}

	public long TotalFileBytes {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(TotalFileBytes))) {
				RaisePropertyChanged(nameof(TruncationProgressText));
			}
		}
	}

	public int LoadedLineCount { get; private set => SetProperty(ref field, value, nameof(LoadedLineCount)); }

	public string TruncationProgressText => FormatLoadedVsTotalProgress(LoadedBytes, TotalFileBytes);

	public string LoadMoreButtonLabel => IsLoadingMore ? AppStrings.PreviewPane_Loading : AppStrings.PreviewPane_LoadMore;

	public string LoadMoreButtonTooltip {
		get {
			if (ActiveKind == FilePreviewKind.BinaryHex || (ActiveKind == FilePreviewKind.ArchiveManifest && ShowRawSourceOverride)) {
				int step = FilePreviewService.GetConfiguredBinaryHexStepBytes();
				return LocalizationManager.FormatText(AppStrings.PreviewPane_LoadMoreBytesFormat, step.ToString("N0"));
			}
			return LocalizationManager.FormatText(AppStrings.PreviewPane_LoadMoreLinesFormat, FilePreviewService.DefaultTextPreviewLines.ToString("N0"));
		}
	}

	public Visibility TextCodeTruncationFooterVisibility =>
		((TextCodeViewVisibility == Visibility.Visible || BinaryHexViewVisibility == Visibility.Visible) && IsTruncated)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility BinaryHexFooterVisibility =>
		(BinaryHexViewVisibility == Visibility.Visible && (IsTruncated || !string.IsNullOrEmpty(HexSelectionSummary)))
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MarkdownTruncationFooterVisibility =>
		(MarkdownViewVisibility == Visibility.Visible && IsTruncated)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility LoadMoreButtonVisibility =>
		CanLoadMore ? Visibility.Visible : Visibility.Collapsed;

	internal static string FormatLoadedVsTotalProgress(long loadedBytes, long totalBytes) {
		long safeLoaded = Math.Max(0L, loadedBytes);
		long safeTotal = Math.Max(safeLoaded, totalBytes);
		bool exactTotal = safeTotal < 100L * 1024L;
		string left = FormatPreviewByteSide(safeLoaded, preferExactBytesUnder100Kb: true);
		string right = FormatPreviewByteSide(safeTotal, preferExactBytesUnder100Kb: exactTotal);
		return $"{left} / {right}";
	}

	private static string FormatPreviewByteSide(long bytes, bool preferExactBytesUnder100Kb) {
		if (bytes <= 0L) {
			return "0 B";
		}
		if ((preferExactBytesUnder100Kb && bytes < 100L * 1024L) || bytes < 1024L) {
			return $"{bytes:N0} B";
		}
		return FileFormatHelper.FormatSize(bytes);
	}

	public IReadOnlyList<MarkdownBlockItemViewModel> MarkdownItems { get; private set => SetProperty(ref field, value, nameof(MarkdownItems)); } = [];

	public StructuredJsonPreviewData? JsonData { get; private set => SetProperty(ref field, value, nameof(JsonData)); }

	public FontSpecimenPreviewData? FontData { get; private set => SetProperty(ref field, value, nameof(FontData)); }

	public ArchiveManifestPreviewData? ArchiveData {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ArchiveData))) {
				RaisePropertyChanged(nameof(ArchiveWarningVisibility));
				RaisePropertyChanged(nameof(ArchiveEntriesVisibility));
				RaisePropertyChanged(nameof(ArchiveEmptyVisibility));
				RaisePropertyChanged(nameof(ArchiveOverflowFooterVisibility));
				RaisePropertyChanged(nameof(ArchiveOverflowFooterText));
			}
		}
	}

	public Visibility ArchiveWarningVisibility =>
		!string.IsNullOrEmpty(ArchiveData?.WarningMessage) ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ArchiveEntriesVisibility =>
		(ArchiveData is { Entries.Count: > 0 }) ? Visibility.Visible : Visibility.Collapsed;

	public Visibility ArchiveEmptyVisibility =>
		(ArchiveData is not null && string.IsNullOrEmpty(ArchiveData.WarningMessage) && ArchiveData.Entries.Count == 0)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility ArchiveOverflowFooterVisibility =>
		(ArchiveData is { OverflowEntryCount: > 0 }) ? Visibility.Visible : Visibility.Collapsed;

	public string ArchiveOverflowFooterText =>
		ArchiveData is { OverflowEntryCount: > 0 } data ? LocalizationManager.FormatText(AppStrings.PreviewPane_ArchiveOverflowFormat, data.OverflowEntryCount.ToString("N0")) : string.Empty;

	public int PdfCurrentPage {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(PdfCurrentPage))) {
				RaisePdfNavigationProperties();
			}
		}
	}

	public int PdfPageCount {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(PdfPageCount))) {
				RaisePdfNavigationProperties();
			}
		}
	}

	public string PdfPageIndicatorText => PdfPageCount > 0 ? $"{PdfCurrentPage} / {PdfPageCount}" : string.Empty;

	public bool CanGoPreviousPdfPage => ActiveKind == FilePreviewKind.PdfDocument && PdfCurrentPage > 1;

	public bool CanGoNextPdfPage => ActiveKind == FilePreviewKind.PdfDocument && PdfCurrentPage < PdfPageCount;

	public BitmapSource? PreviewBitmap { get; private set => SetProperty(ref field, value, nameof(PreviewBitmap)); }

	public ImagePreviewData? CurrentImageData { get; private set; }

	public double ImageZoomScale {
		get;
		set {
			double clamped = Math.Clamp(value, 0.01, 32.0);
			if (SetProperty(ref field, clamped, nameof(ImageZoomScale))) {
				RaisePropertyChanged(nameof(ImageZoomPercentText));
				RaisePropertyChanged(nameof(ImageZoomButtonTooltip));
			}
		}
	}

	public PreviewImageFitMode CurrentImageFitMode {
		get;
		set {
			if (SetProperty(ref field, value, nameof(CurrentImageFitMode))) {
				RaisePropertyChanged(nameof(IsImageFitWindowActive));
				RaisePropertyChanged(nameof(IsImageFitWidthActive));
				RaisePropertyChanged(nameof(IsImageActualSizeActive));
				RaisePropertyChanged(nameof(ImageZoomButtonTooltip));
			}
		}
	}

	public bool IsImageFitWindowActive => CurrentImageFitMode == PreviewImageFitMode.FitWindow;

	public bool IsImageFitWidthActive => CurrentImageFitMode == PreviewImageFitMode.FitWidth;

	public bool IsImageActualSizeActive => CurrentImageFitMode == PreviewImageFitMode.ActualSize;

	public string ImageZoomPercentText => $"{Math.Max(1.0, Math.Round(ImageZoomScale * 100.0)):0}%";

	public string ImageZoomButtonTooltip {
		get {
			string modeLabel = CurrentImageFitMode switch {
				PreviewImageFitMode.FitWindow => AppStrings.PreviewPane_FitWindow,
				PreviewImageFitMode.FitWidth => AppStrings.PreviewPane_FitWidth,
				PreviewImageFitMode.ActualSize => AppStrings.PreviewPane_ActualSize1to1,
				_ => AppStrings.PreviewPane_ManualZoom,
			};
			return LocalizationManager.FormatText(AppStrings.PreviewPane_ZoomTooltipFormat, ImageZoomPercentText, modeLabel);
		}
	}

	public bool IsAnimatedGif {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsAnimatedGif))) {
				RaisePropertyChanged(nameof(GifControlsVisibility));
			}
		}
	}

	public Visibility GifControlsVisibility =>
		ImageViewVisibility == Visibility.Visible && IsAnimatedGif
			? Visibility.Visible
			: Visibility.Collapsed;

	public bool IsGifPlaying {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsGifPlaying))) {
				RaisePropertyChanged(nameof(GifPlayPauseIcon));
				RaisePropertyChanged(nameof(GifPlayPauseTooltip));
			}
		}
	}

	public IconNameEnum GifPlayPauseIcon => IsGifPlaying ? IconNameEnum.Pause_Filled : IconNameEnum.Play_Filled;

	public string GifPlayPauseTooltip => IsGifPlaying ? AppStrings.PreviewPane_Pause : AppStrings.PreviewPane_Play;

	public int GifCurrentFrame {
		get;
		set {
			if (SetProperty(ref field, Math.Max(1, value), nameof(GifCurrentFrame))) {
				RaisePropertyChanged(nameof(GifFrameIndicatorText));
			}
		}
	}

	public int GifFrameCount {
		get;
		set {
			if (SetProperty(ref field, Math.Max(1, value), nameof(GifFrameCount))) {
				RaisePropertyChanged(nameof(GifFrameIndicatorText));
			}
		}
	}

	public string GifFrameIndicatorText => LocalizationManager.FormatText(AppStrings.PreviewPane_GifFrameFormat, GifCurrentFrame, GifFrameCount);

	public IReadOnlyList<PreviewKeyValueItem> KeyValueProperties {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(KeyValueProperties))) {
				RebuildKeyValueLayoutRows();
			}
		}
	} = [];

	public IReadOnlyList<PreviewKeyValueLayoutRowViewModel> KeyValueLayoutRows { get; private set => SetProperty(ref field, value, nameof(KeyValueLayoutRows)); } = [];

	private void RebuildKeyValueLayoutRows() {
		IReadOnlyList<PreviewKeyValueItem> source = KeyValueProperties;
		if (source.Count == 0) {
			KeyValueLayoutRows = [];
			return;
		}

		List<PreviewKeyValueLayoutRowViewModel> rows = new(source.Count);
		if (!IsBottomDocked) {
			foreach (PreviewKeyValueItem item in source) {
				rows.Add(new PreviewKeyValueLayoutRowViewModel(item, null, isTwoColumn: false));
			}
			KeyValueLayoutRows = rows;
			return;
		}

		PreviewKeyValueItem? pendingLeft = null;
		foreach (PreviewKeyValueItem item in source) {
			bool shouldSpanFullWidth = string.Equals(item.Key, AppStrings.Preview_Prop_FullPath, StringComparison.Ordinal)
				|| string.Equals(item.Key, AppStrings.Preview_Prop_AssemblyIdentity, StringComparison.Ordinal)
				|| (item.Value?.Length ?? 0) >= 44;

			if (shouldSpanFullWidth) {
				if (pendingLeft is not null) {
					rows.Add(new PreviewKeyValueLayoutRowViewModel(pendingLeft, null, isTwoColumn: true));
					pendingLeft = null;
				}
				rows.Add(new PreviewKeyValueLayoutRowViewModel(item, null, isTwoColumn: false));
			} else if (pendingLeft is null) {
				pendingLeft = item;
			} else {
				rows.Add(new PreviewKeyValueLayoutRowViewModel(pendingLeft, item, isTwoColumn: true));
				pendingLeft = null;
			}
		}

		if (pendingLeft is not null) {
			rows.Add(new PreviewKeyValueLayoutRowViewModel(pendingLeft, null, isTwoColumn: true));
		}
		KeyValueLayoutRows = rows;
	}

	public IReadOnlyList<string> ReferencedAssemblies {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(ReferencedAssemblies))) {
				RaisePropertyChanged(nameof(ReferencedAssembliesHeader));
				RaisePropertyChanged(nameof(ReferencedAssembliesVisibility));
			}
		}
	} = [];

	public string ReferencedAssembliesHeader => LocalizationManager.FormatText(AppStrings.PreviewPane_ReferencedAssembliesFormat, ReferencedAssemblies.Count);

	public Visibility ReferencedAssembliesVisibility =>
		ReferencedAssemblies.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

	public string ErrorText { get; private set => SetProperty(ref field, value ?? string.Empty, nameof(ErrorText)); } = string.Empty;

	public MediaPreviewData? MediaData {
		get;
		private set {
			if (SetProperty(ref field, value, nameof(MediaData))) {
				RaisePropertyChanged(nameof(MediaPosterBitmap));
				RaisePropertyChanged(nameof(MediaProperties));
				RaisePropertyChanged(nameof(MediaContainerLabel));
				RaisePropertyChanged(nameof(IsMediaArchiveEntry));
				RaiseModeVisibilities();
			}
		}
	}

	public BitmapSource? MediaPosterBitmap => MediaData?.PosterBitmap;

	public IReadOnlyList<PreviewKeyValueItem> MediaProperties => MediaData?.Properties ?? [];

	public string MediaContainerLabel => MediaData?.ContainerLabel ?? string.Empty;

	public bool IsMediaArchiveEntry => MediaData?.IsArchiveEntry == true;

	public bool IsMediaLoading {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsMediaLoading))) {
				RaisePropertyChanged(nameof(MediaVideoStatusVisibility));
				RaisePropertyChanged(nameof(MediaVideoStatusText));
			}
		}
	}

	public bool IsMediaPlaying {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsMediaPlaying))) {
				RaisePropertyChanged(nameof(MediaPlayPauseIcon));
				RaisePropertyChanged(nameof(MediaPlayPauseTooltip));
			}
		}
	}

	public bool IsMediaMuted {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsMediaMuted))) {
				RaisePropertyChanged(nameof(MediaMuteIcon));
				RaisePropertyChanged(nameof(MediaMuteTooltip));
			}
		}
	}

	public bool IsMediaLoopEnabled {
		get;
		set {
			if (SetProperty(ref field, value, nameof(IsMediaLoopEnabled))) {
				RaisePropertyChanged(nameof(MediaLoopTooltip));
			}
		}
	}

	public int MediaVolume {
		get;
		set {
			int clamped = Math.Clamp(value, 0, 100);
			if (SetProperty(ref field, clamped, nameof(MediaVolume))) {
				RaisePropertyChanged(nameof(MediaMuteIcon));
				RaisePropertyChanged(nameof(MediaMuteTooltip));
			}
		}
	}

	public double MediaDurationSeconds {
		get;
		set {
			double safe = double.IsFinite(value) && value > 0 ? value : 0.0;
			if (SetProperty(ref field, safe, nameof(MediaDurationSeconds))) {
				RaisePropertyChanged(nameof(MediaSeekMaximum));
				RaisePropertyChanged(nameof(MediaTimeText));
			}
		}
	}

	public double MediaSeekMaximum => MediaDurationSeconds > 0.0 ? MediaDurationSeconds : 1.0;

	public double MediaPositionSeconds {
		get;
		set {
			double safe = double.IsFinite(value) && value > 0 ? value : 0.0;
			if (SetProperty(ref field, safe, nameof(MediaPositionSeconds))) {
				RaisePropertyChanged(nameof(MediaTimeText));
			}
		}
	}

	public string MediaTimeText => $"{FormatClockSeconds(MediaPositionSeconds)} / {FormatDurationClockSeconds(MediaDurationSeconds)}";

	public string? MediaPlaybackError {
		get;
		set {
			if (SetProperty(ref field, value, nameof(MediaPlaybackError))) {
				RaisePropertyChanged(nameof(MediaVideoStatusVisibility));
				RaisePropertyChanged(nameof(MediaVideoStatusText));
				RaisePropertyChanged(nameof(MediaAudioStatusVisibility));
				RaisePropertyChanged(nameof(MediaAudioStatusText));
				RaiseModeVisibilities();
			}
		}
	}

	public string MediaVideoStatusText {
		get {
			if (!string.IsNullOrEmpty(MediaPlaybackError)) {
				return MediaPlaybackError;
			}
			if (IsMediaArchiveEntry) {
				return AppStrings.PreviewPane_ArchiveVideoUnsupported;
			}
			return IsMediaLoading ? AppStrings.PreviewPane_LoadingVideo : string.Empty;
		}
	}

	public string MediaAudioStatusText {
		get {
			if (!string.IsNullOrEmpty(MediaPlaybackError)) {
				return MediaPlaybackError;
			}
			if (IsMediaArchiveEntry) {
				return AppStrings.PreviewPane_ArchiveAudioUnsupported;
			}
			return IsMediaLoading ? AppStrings.PreviewPane_LoadingAudio : string.Empty;
		}
	}

	public IconNameEnum MediaPlayPauseIcon => IsMediaPlaying ? IconNameEnum.Pause_Filled : IconNameEnum.Play_Filled;

	public string MediaPlayPauseTooltip => IsMediaPlaying ? AppStrings.PreviewPane_Pause : AppStrings.PreviewPane_Play;

	public IconNameEnum MediaMuteIcon => (IsMediaMuted || MediaVolume <= 0)
		? IconNameEnum.SpeakerOff_Regular
		: (MediaVolume < 50 ? IconNameEnum.Speaker1_Regular : IconNameEnum.Speaker2_Regular);

	public string MediaMuteTooltip => IsMediaMuted ? AppStrings.PreviewPane_Unmute : AppStrings.PreviewPane_Mute;

	public string MediaLoopTooltip => IsMediaLoopEnabled ? AppStrings.PreviewPane_LoopOff : AppStrings.PreviewPane_LoopOn;

	// ==================== 各视图层显隐计算 ====================

	public Visibility EmptySelectionVisibility => ActiveKind == FilePreviewKind.None ? Visibility.Visible : Visibility.Collapsed;

	public Visibility TextCodeViewVisibility =>
		(ActiveKind == FilePreviewKind.PlainText
			|| (ShowRawSourceOverride && ActiveKind is FilePreviewKind.Markdown or FilePreviewKind.TabularCsv or FilePreviewKind.StructuredJson))
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility BinaryHexViewVisibility =>
		(ActiveKind == FilePreviewKind.BinaryHex
			|| (ActiveKind == FilePreviewKind.ArchiveManifest && ShowRawSourceOverride))
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility ArchiveManifestViewVisibility =>
		(ActiveKind == FilePreviewKind.ArchiveManifest && !ShowRawSourceOverride)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MarkdownViewVisibility =>
		(ActiveKind == FilePreviewKind.Markdown && !ShowRawSourceOverride)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility CsvTableViewVisibility =>
		(ActiveKind == FilePreviewKind.TabularCsv && !ShowRawSourceOverride)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility StructuredJsonViewVisibility =>
		(ActiveKind == FilePreviewKind.StructuredJson && !ShowRawSourceOverride)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility FontSpecimenViewVisibility =>
		ActiveKind == FilePreviewKind.FontSpecimen
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility ImageViewVisibility =>
		ActiveKind is FilePreviewKind.Image or FilePreviewKind.PdfDocument
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility KeyValueInspectorVisibility =>
		ActiveKind is FilePreviewKind.PeAssembly or FilePreviewKind.DirectoryOrDrive
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility ErrorViewVisibility => ActiveKind == FilePreviewKind.Error ? Visibility.Visible : Visibility.Collapsed;

	public Visibility MediaViewVisibility =>
		ActiveKind is FilePreviewKind.MediaVideo or FilePreviewKind.MediaAudio
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MediaVideoStageVisibility =>
		ActiveKind == FilePreviewKind.MediaVideo
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MediaAudioStageVisibility =>
		ActiveKind == FilePreviewKind.MediaAudio
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MediaControlsVisibility =>
		ActiveKind is FilePreviewKind.MediaVideo or FilePreviewKind.MediaAudio
		&& !IsMediaArchiveEntry
		&& string.IsNullOrEmpty(MediaPlaybackError)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MediaVideoStatusVisibility =>
		ActiveKind == FilePreviewKind.MediaVideo
		&& (IsMediaArchiveEntry || !string.IsNullOrEmpty(MediaPlaybackError) || IsMediaLoading)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility MediaAudioStatusVisibility =>
		ActiveKind == FilePreviewKind.MediaAudio
		&& (IsMediaArchiveEntry || !string.IsNullOrEmpty(MediaPlaybackError) || IsMediaLoading)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility OpenExternalMediaButtonVisibility =>
		ActiveKind is FilePreviewKind.MediaVideo or FilePreviewKind.MediaAudio
		&& !IsMediaArchiveEntry
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility RawToggleVisibility =>
		ActiveKind is FilePreviewKind.Markdown or FilePreviewKind.TabularCsv or FilePreviewKind.StructuredJson or FilePreviewKind.ArchiveManifest
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility CopyTextButtonVisibility =>
		ActiveKind is FilePreviewKind.PlainText or FilePreviewKind.Markdown or FilePreviewKind.TabularCsv or FilePreviewKind.BinaryHex or FilePreviewKind.StructuredJson or FilePreviewKind.ArchiveManifest
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility TextWordWrapToggleVisibility =>
		TextCodeViewVisibility == Visibility.Visible && ActiveKind != FilePreviewKind.BinaryHex
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility PreviewFindButtonVisibility =>
		(TextCodeViewVisibility == Visibility.Visible || BinaryHexViewVisibility == Visibility.Visible)
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility ImageToolbarVisibility =>
		ActiveKind is FilePreviewKind.Image or FilePreviewKind.PdfDocument
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility CopyImageButtonVisibility =>
		ActiveKind is FilePreviewKind.Image or FilePreviewKind.PdfDocument && PreviewBitmap is not null
			? Visibility.Visible
			: Visibility.Collapsed;

	public Visibility PdfPagerVisibility =>
		ActiveKind == FilePreviewKind.PdfDocument && PdfPageCount > 1
			? Visibility.Visible
			: Visibility.Collapsed;

	public string RawToggleButtonLabel {
		get {
			if (ActiveKind == FilePreviewKind.ArchiveManifest) {
				return ShowRawSourceOverride ? AppStrings.PreviewPane_ToggleManifest : "Hex";
			}
			if (ShowRawSourceOverride) {
				return ActiveKind switch {
					FilePreviewKind.TabularCsv => AppStrings.PreviewPane_ToggleTable,
					FilePreviewKind.StructuredJson => AppStrings.PreviewPane_ToggleTree,
					_ => AppStrings.PreviewPane_ToggleRendered,
				};
			}
			return AppStrings.PreviewPane_ToggleSource;
		}
	}

	public IconNameEnum RawToggleButtonIcon {
		get {
			if (ActiveKind == FilePreviewKind.ArchiveManifest) {
				return ShowRawSourceOverride ? IconNameEnum.FolderZip_Regular : IconNameEnum.Code_Regular;
			}
			return ShowRawSourceOverride
				? (ActiveKind switch {
					FilePreviewKind.TabularCsv => IconNameEnum.Table_Regular,
					FilePreviewKind.StructuredJson => IconNameEnum.Braces_Regular,
					_ => IconNameEnum.DocumentText_Regular,
				})
				: IconNameEnum.Code_Regular;
		}
	}

	public string RawToggleButtonTooltip => ActiveKind == FilePreviewKind.ArchiveManifest
		? AppStrings.PreviewPane_Tooltip_ToggleArchiveHex
		: AppStrings.PreviewPane_Tooltip_ToggleFormattedSource;

	// ==================== 命令 ====================

	public IDelegateCommand ToggleRawSourceCommand => field ??= new DelegateCommand(() => {
		ShowRawSourceOverride = !ShowRawSourceOverride;
	});

	public IDelegateCommand LoadMorePreviewCommand => field ??= new DelegateCommand(
		() => _ = LoadMorePreviewAsync(),
		() => CanLoadMore && !IsLoadingMore
	);

	public IDelegateCommand ToggleTextWordWrapCommand => field ??= new DelegateCommand(() => {
		IsTextWordWrapEnabled = !IsTextWordWrapEnabled;
	});

	public IDelegateCommand CopyPreviewTextCommand => field ??= new DelegateCommand(() => {
		string toCopy;
		string toast;
		if (ActiveKind == FilePreviewKind.ArchiveManifest && !ShowRawSourceOverride && ArchiveData is not null) {
			toCopy = FormatArchiveManifestCopyText(HeaderTitle, ArchiveData);
			toast = AppStrings.PreviewPane_Toast_CopiedManifest;
		} else if (ActiveKind == FilePreviewKind.StructuredJson && !ShowRawSourceOverride && JsonData is not null) {
			toCopy = JsonData.PrettyFormattedJson;
			toast = AppStrings.PreviewPane_Toast_CopiedText;
		} else {
			toCopy = RawTextContent;
			toast = AppStrings.PreviewPane_Toast_CopiedText;
		}
		if (!string.IsNullOrEmpty(toCopy) && ExplorerClipboardService.Instance.SetPlainText(toCopy)) {
			statusNotificationCallback?.Invoke(toast);
		}
	});

	private static string FormatArchiveManifestCopyText(string title, ArchiveManifestPreviewData data) {
		System.Text.StringBuilder sb = new();
		_ = sb.Append(title).Append(" [").Append(data.FormatLabel).AppendLine("]");
		if (!string.IsNullOrEmpty(data.WarningMessage)) {
			_ = sb.AppendLine(data.WarningMessage);
			return sb.ToString().TrimEnd();
		}
		_ = sb.Append(LocalizationManager.FormatText(AppStrings.Preview_ArchiveFilesAndDirsFormat, data.TotalFileCount.ToString("N0"), data.TotalDirectoryCount.ToString("N0")))
			.Append("  |  ")
			.Append(FileFormatHelper.FormatSize(data.UncompressedBytes)).Append(" -> ")
			.AppendLine(FileFormatHelper.FormatSize(data.CompressedBytes));
		foreach (ArchiveManifestEntryItem item in data.Entries) {
			if (item.Depth > 0) {
				_ = sb.Append("  ");
			}
			_ = sb.Append(item.Name).Append("  (").Append(item.RightMetaText).AppendLine(")");
		}
		return sb.ToString().TrimEnd();
	}

	public IDelegateCommand CopyPreviewImageCommand => field ??= new DelegateCommand(() => {
		BitmapSource? bitmap = ResolveCurrentPreviewBitmapCallback?.Invoke() ?? PreviewBitmap;
		if (bitmap is null) {
			return;
		}
		try {
			Clipboard.SetImage(bitmap);
			statusNotificationCallback?.Invoke(AppStrings.PreviewPane_Toast_CopiedImage);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public IDelegateCommand PreviousPdfPageCommand => field ??= new DelegateCommand(
		() => _ = ChangePdfPageAsync(PdfCurrentPage - 1),
		() => CanGoPreviousPdfPage
	);

	public IDelegateCommand NextPdfPageCommand => field ??= new DelegateCommand(
		() => _ = ChangePdfPageAsync(PdfCurrentPage + 1),
		() => CanGoNextPdfPage
	);

	public IDelegateCommand FitImageCommand => field ??= new DelegateCommand(() => {
		ImageFitModeRequested?.Invoke(PreviewImageFitMode.FitWindow);
	});

	public IDelegateCommand FitImageWidthCommand => field ??= new DelegateCommand(() => {
		ImageFitModeRequested?.Invoke(PreviewImageFitMode.FitWidth);
	});

	public IDelegateCommand ActualSizeImageCommand => field ??= new DelegateCommand(() => {
		ImageFitModeRequested?.Invoke(PreviewImageFitMode.ActualSize);
	});

	public IDelegateCommand ToggleGifPlayPauseCommand => field ??= new DelegateCommand(() => {
		GifTogglePlayPauseRequested?.Invoke();
	});

	public IDelegateCommand RewindGifCommand => field ??= new DelegateCommand(() => {
		GifRewindRequested?.Invoke();
	});

	public IDelegateCommand ToggleDockPositionCommand => field ??= new DelegateCommand(() => {
		if (requestDockPositionToggleCallback is not null) {
			requestDockPositionToggleCallback();
		} else {
			DockPosition = DockPosition == PreviewPaneDockPosition.Bottom
				? PreviewPaneDockPosition.Right
				: PreviewPaneDockPosition.Bottom;
		}
	});

	public IDelegateCommand ClosePaneCommand => field ??= new DelegateCommand(() => {
		if (requestCloseCallback is not null) {
			requestCloseCallback();
		} else {
			IsOpen = false;
		}
	});

	public IDelegateCommand OpenExternalMediaCommand => field ??= new DelegateCommand(() => {
		MediaPreviewData? media = MediaData;
		if (media is null || media.IsArchiveEntry || string.IsNullOrWhiteSpace(media.MediaPath)) {
			return;
		}
		try {
			_ = Process.Start(new ProcessStartInfo(media.MediaPath) {
				UseShellExecute = true,
			});
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	});

	public FilePreviewPaneViewModel() {
		HeaderIcon = IconNameEnum.Eye_Regular;
		HeaderIconBrush = FileNameColorFilterService.Instance.GetFrozenBrush(Color.FromRgb(156, 163, 175));
		HeaderTitle = AppStrings.PreviewPane_Title;
		ImageZoomScale = 1.0;
		CurrentImageFitMode = PreviewImageFitMode.FitWindow;
		GifCurrentFrame = 1;
		GifFrameCount = 1;
		MediaVolume = 80;
		ActiveKind = FilePreviewKind.None;
		GitSubPane.PropertyChanged += (_, args) => {
			if (args.PropertyName is nameof(GitInspectorSubPaneViewModel.TotalChangedCount)
				or nameof(GitInspectorSubPaneViewModel.ChangedBadgeText)) {
				RaisePropertyChanged(nameof(DockDropdownSwitcherLabel));
				RaisePropertyChanged(nameof(DockDropdownSwitcherTitle));
				RaisePropertyChanged(nameof(DockDropdownGitBadgeVisibility));
			}
		};
		PluginManagerService.Instance.DockPanelsChanged += OnPluginDockPanelsChanged;
		FileIconService.Instance.NativeIconsLoaded += OnNativeIconsLoaded;
		RefreshPluginDockPages();
	}

	private void OnPluginDockPanelsChanged() {
		System.Windows.Threading.Dispatcher? disp = Application.Current?.Dispatcher;
		if (disp is not null && !disp.CheckAccess()) {
			_ = disp.BeginInvoke(RefreshPluginDockPages);
		} else {
			RefreshPluginDockPages();
		}
	}

	public void UpdateMediaMetadataFromPlayer(string? enrichedSubtitle, IReadOnlyList<PreviewKeyValueItem>? enrichedProperties) {
		if (!string.IsNullOrWhiteSpace(enrichedSubtitle)) {
			SubtitleMeta = enrichedSubtitle;
		}
		if (enrichedProperties is not null && enrichedProperties.Count > 0 && MediaData is not null) {
			MediaData = MediaData with { Properties = enrichedProperties };
		}
	}

	private static string FormatClockSeconds(double seconds) {
		if (!double.IsFinite(seconds) || seconds < 0.0) {
			seconds = 0.0;
		}
		TimeSpan ts = TimeSpan.FromSeconds(seconds);
		return ts.TotalHours >= 1.0
			? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
			: $"{ts.Minutes:D2}:{ts.Seconds:D2}";
	}

	internal static string FormatDurationClockSeconds(double seconds) {
		if (!double.IsFinite(seconds) || seconds <= 0.0) {
			return "00:00";
		}
		return FormatClockSeconds(seconds < 1.0 ? 1.0 : seconds);
	}

	public void AttachCloseHandler(Action onCloseRequested) => requestCloseCallback = onCloseRequested;

	public void AttachDockPositionToggleHandler(Action onToggleRequested) => requestDockPositionToggleCallback = onToggleRequested;

	public void ReloadCurrentEntryIfOpen() {
		if (IsOpen && hasPendingEntry && pendingOrCurrentEntry is FileEntry entry) {
			_ = LoadEntryPreviewAsync(entry);
		}
	}

	public async Task LoadMorePreviewAsync() {
		if (!CanLoadMore || IsLoadingMore || pendingOrCurrentEntry is not FileEntry entry) {
			return;
		}

		int nextHex = currentRequestedHexBytes;
		int nextTextBytes = currentRequestedTextBytes;
		int nextTextLines = currentRequestedTextLines;

		if (ActiveKind == FilePreviewKind.BinaryHex || (ActiveKind == FilePreviewKind.ArchiveManifest && ShowRawSourceOverride)) {
			int stepHex = FilePreviewService.GetConfiguredBinaryHexStepBytes();
			long targetHex = (long)Math.Max(currentRequestedHexBytes, (int)Math.Min(LoadedBytes, int.MaxValue)) + stepHex;
			nextHex = (int)Math.Clamp(targetHex, FilePreviewService.MinBinaryHexPreviewBytes, FilePreviewService.MaxCumulativeBinaryHexBytes);
		} else {
			nextTextLines = Math.Clamp(
				Math.Max(currentRequestedTextLines, LoadedLineCount) + FilePreviewService.DefaultTextPreviewLines,
				FilePreviewService.DefaultTextPreviewLines,
				FilePreviewService.MaxCumulativeTextPreviewLines
			);
			nextTextBytes = Math.Clamp(
				currentRequestedTextBytes + FilePreviewService.DefaultTextPreviewBytes,
				FilePreviewService.DefaultTextPreviewBytes,
				FilePreviewService.MaxCumulativeTextPreviewBytes
			);
		}

		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, cts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		IsLoadingMore = true;
		try {
			FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildExtendedPreviewAsync(
				entry,
				nextHex,
				nextTextBytes,
				nextTextLines,
				token
			);
			if (token.IsCancellationRequested) {
				return;
			}
			ApplySnapshot(snap, preserveRawSourceToggle: true);
		} catch (OperationCanceledException) {
		} finally {
			IsLoadingMore = false;
		}
	}

	private void RaiseTruncationProperties() {
		RaisePropertyChanged(nameof(TruncationProgressText));
		RaisePropertyChanged(nameof(LoadMoreButtonLabel));
		RaisePropertyChanged(nameof(LoadMoreButtonTooltip));
		RaisePropertyChanged(nameof(TextCodeTruncationFooterVisibility));
		RaisePropertyChanged(nameof(BinaryHexFooterVisibility));
		RaisePropertyChanged(nameof(MarkdownTruncationFooterVisibility));
		RaisePropertyChanged(nameof(LoadMoreButtonVisibility));
		LoadMorePreviewCommand.RaiseCanExecuteChanged();
	}

	public void UpdateTargetEntry(FileEntry? focusedOrSelectedEntry, bool deferForInteraction = false) {
		if (focusedOrSelectedEntry is null) {
			hasPendingEntry = false;
			pendingOrCurrentEntry = null;
			CancelActiveLoad();
			ResetToEmptyState();
			RaisePropertyChanged(nameof(HeaderSwitcherDividerVisibility));
			RaisePropertyChanged(nameof(PreviewHeaderTitleVisibility));
			return;
		}

		FileEntry entry = focusedOrSelectedEntry.Value;
		if (hasPendingEntry
			&& pendingOrCurrentEntry is FileEntry prev
			&& string.Equals(prev.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)
			&& prev.ModifiedTime == entry.ModifiedTime
			&& prev.SizeBytes == entry.SizeBytes
			&& ActiveKind != FilePreviewKind.None) {
			return;
		}

		bool hadPending = hasPendingEntry;
		hasPendingEntry = true;
		pendingOrCurrentEntry = entry;
		if (!hadPending) {
			RaisePropertyChanged(nameof(HeaderSwitcherDividerVisibility));
			RaisePropertyChanged(nameof(PreviewHeaderTitleVisibility));
		}
		GitSubPane.OnWorkspaceFocusedEntryChanged(entry);

		if (!IsOpen) {
			return;
		}

		long now = Environment.TickCount64;
		bool isRapidSweep = now - lastTargetUpdateTickMs < RapidSwitchWindowMs;
		lastTargetUpdateTickMs = now;

		if ((deferForInteraction || isRapidSweep) && Application.Current?.Dispatcher is { } uiDisp) {
			// 快速翻页或虚线框选拖拽中：即时刷新标题与图标并清空旧文件副标题，按后台防抖延迟较重的文件解码与渲染，杜绝首部与旧元数据撕裂
			UpdateHeaderIconForEntry(in entry);
			HeaderTitle = string.IsNullOrEmpty(entry.Name) ? entry.FullPath : entry.Name;
			if (!string.Equals(activeSnapshotFullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)) {
				SubtitleMeta = string.Empty;
			}
			ScheduleDebouncedPreviewLoad(uiDisp, deferForInteraction ? MarqueeSwitchDebounceMs : RapidSwitchDebounceMs);
		} else {
			StopRapidSwitchDebounceTimer();
			_ = LoadEntryPreviewAsync(entry);
		}
	}

	public void FlushPendingTargetUpdate() {
		if (rapidSwitchDebounceTimer is { IsEnabled: true }) {
			StopRapidSwitchDebounceTimer();
			if (IsOpen && hasPendingEntry && pendingOrCurrentEntry is FileEntry entry) {
				_ = LoadEntryPreviewAsync(entry);
			}
		}
	}

	private void ScheduleDebouncedPreviewLoad(System.Windows.Threading.Dispatcher dispatcher, int delayMs) {
		TimeSpan interval = TimeSpan.FromMilliseconds(delayMs);
		if (rapidSwitchDebounceTimer is null) {
			rapidSwitchDebounceTimer = new System.Windows.Threading.DispatcherTimer(
				interval,
				System.Windows.Threading.DispatcherPriority.Background,
				OnRapidSwitchDebounceTick,
				dispatcher
			);
		} else {
			rapidSwitchDebounceTimer.Stop();
			rapidSwitchDebounceTimer.Interval = interval;
			rapidSwitchDebounceTimer.Start();
		}
	}

	private void OnRapidSwitchDebounceTick(object? sender, EventArgs e) {
		StopRapidSwitchDebounceTimer();
		if (IsOpen && hasPendingEntry && pendingOrCurrentEntry is FileEntry entry) {
			_ = LoadEntryPreviewAsync(entry);
		}
	}

	private void StopRapidSwitchDebounceTimer() => rapidSwitchDebounceTimer?.Stop();

	public async Task LoadEntryPreviewAsync(FileEntry entry) {
		hasPendingEntry = true;
		pendingOrCurrentEntry = entry;
		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, cts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		// 切换到新条目（尤其是返回上级目录选中文件夹或非同一媒体文件）时，零延迟立即释放上一媒体文件的底层 FileStream
		if (MediaData is not null
			&& (entry.Kind != FileEntryKind.File || !string.Equals(MediaData.MediaPath, entry.FullPath, StringComparison.OrdinalIgnoreCase))) {
			MediaData = null;
			IsMediaLoading = false;
			IsMediaPlaying = false;
			MediaStopRequested?.Invoke();
		}

		UpdateHeaderIconForEntry(in entry);
		HeaderTitle = string.IsNullOrEmpty(entry.Name) ? entry.FullPath : entry.Name;
		if (!string.Equals(activeSnapshotFullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase)) {
			SubtitleMeta = string.Empty;
		}

		try {
			FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildPreviewAsync(entry, token);
			if (token.IsCancellationRequested) {
				return;
			}
			ApplySnapshot(snap, preserveRawSourceToggle: false, preserveImageViewport: true);
		} catch (OperationCanceledException) {
		}
	}

	public void ReleasePreviewHandlesUnderPaths(IReadOnlyList<string> normalizedTargets) {
		if (normalizedTargets is null || normalizedTargets.Count == 0) {
			return;
		}

		if (pendingOrCurrentEntry is FileEntry cur
			&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(cur.FullPath, normalizedTargets)) {
			CancelActiveLoad();
		}

		if (MediaData is not null
			&& ExplorerSelfHandleCoordinator.IsSameOrDescendantOfAny(MediaData.MediaPath, normalizedTargets)) {
			CancelActiveLoad();
			IsMediaLoading = false;
			IsMediaPlaying = false;
			MediaStopRequested?.Invoke();
		}
	}

	private void ApplySnapshot(FilePreviewSnapshot snap, bool preserveRawSourceToggle = false, bool preserveImageViewport = false) {
		if (!preserveRawSourceToggle) {
			ShowRawSourceOverride = false;
		}
		IsLoadingMore = false;
		activeSnapshotFullPath = snap.FullPath;
		HeaderTitle = string.IsNullOrEmpty(snap.FileName) ? snap.FullPath : snap.FileName;
		SubtitleMeta = snap.SubtitleMeta;
		LineNumbersGutter = snap.LineNumbersGutter;
		if (!preserveRawSourceToggle) {
			OverrideSyntaxLanguageId = null;
		}
		DetectedSyntaxLanguageId = snap.DetectedSyntaxLanguageId;
		RawTextContent = snap.RawTextContent;
		BinaryHexBytes = snap.BinaryBytes ?? [];
		if (snap.Kind is not FilePreviewKind.BinaryHex and not FilePreviewKind.ArchiveManifest) {
			HexSelectionSummary = string.Empty;
		}
		IsTruncated = snap.IsTruncated;
		CanLoadMore = snap.CanLoadMore;
		LoadedBytes = snap.LoadedBytes;
		TotalFileBytes = snap.TotalFileBytes;
		LoadedLineCount = snap.LoadedLineCount;
		currentRequestedHexBytes = snap.RequestedHexBytes > 0 ? snap.RequestedHexBytes : FilePreviewService.GetConfiguredBinaryHexStepBytes();
		currentRequestedTextBytes = snap.RequestedTextBytes > 0 ? snap.RequestedTextBytes : FilePreviewService.DefaultTextPreviewBytes;
		currentRequestedTextLines = snap.RequestedTextLines > 0 ? snap.RequestedTextLines : FilePreviewService.DefaultTextPreviewLines;
		ErrorText = snap.ErrorMessage ?? string.Empty;

		if (snap.MarkdownBlocks.Count > 0) {
			List<MarkdownBlockItemViewModel> mdVms = new(snap.MarkdownBlocks.Count);
			foreach (MarkdownPreviewBlock b in snap.MarkdownBlocks) {
				mdVms.Add(new MarkdownBlockItemViewModel(b));
			}
			MarkdownItems = mdVms;
		} else {
			MarkdownItems = [];
		}

		JsonData = snap.JsonData;
		FontData = snap.FontData;
		ArchiveData = snap.ArchiveData;
		if (snap.PdfData is not null) {
			PdfPageCount = snap.PdfData.PageCount;
			PdfCurrentPage = snap.PdfData.CurrentPageNumber;
		} else {
			PdfPageCount = 0;
			PdfCurrentPage = 0;
		}

		CurrentImageData = snap.ImageData;
		if (snap.ImageData is not null) {
			PreviewBitmap = snap.ImageData.Bitmap;
			IsAnimatedGif = snap.ImageData.AnimatedGifBytes is { Length: > 0 };
			GifFrameCount = Math.Max(1, snap.ImageData.FrameCount);
			GifCurrentFrame = 1;
			IsGifPlaying = IsAnimatedGif;
		} else {
			PreviewBitmap = null;
			IsAnimatedGif = false;
			IsGifPlaying = false;
			GifCurrentFrame = 1;
			GifFrameCount = 1;
		}

		if (snap.PeData is not null) {
			KeyValueProperties = snap.PeData.Properties;
			ReferencedAssemblies = snap.PeData.ReferencedAssemblies;
		} else if (snap.SummaryItems.Count > 0) {
			KeyValueProperties = snap.SummaryItems;
			ReferencedAssemblies = [];
		} else {
			KeyValueProperties = [];
			ReferencedAssemblies = [];
		}

		MediaPlaybackError = null;
		IsMediaPlaying = false;
		MediaPositionSeconds = 0.0;
		if (snap.MediaData is not null) {
			MediaData = snap.MediaData;
			MediaDurationSeconds = snap.MediaData.Duration100Ns > 0
				? TimeSpan.FromTicks(snap.MediaData.Duration100Ns).TotalSeconds
				: 0.0;
			IsMediaLoading = !snap.MediaData.IsArchiveEntry;
		} else {
			MediaData = null;
			MediaDurationSeconds = 0.0;
			IsMediaLoading = false;
		}

		if (snap.Kind == FilePreviewKind.PluginCustomView) {
			if (snap.PluginViewFactory is not null) {
				try {
					ActivePluginPreviewView = snap.PluginViewFactory();
				} catch (Exception ex) {
					Debug.WriteLine(ex);
					if (!string.IsNullOrEmpty(snap.PluginId)) {
						PluginManagerService.Instance.NotifyPluginUiFault(snap.PluginId, "PreviewView", ex);
					}
					ActivePluginPreviewView = null;
					ErrorText = LocalizationManager.FormatText(AppStrings.PreviewPane_PluginControlFailedFormat, ex.Message);
				}
			} else if (snap.PluginProperties is { Count: > 0 }) {
				System.Windows.Controls.StackPanel kvPanel = new() { Margin = new Thickness(12) };
				foreach (PreviewKeyValueItem kv in snap.PluginProperties) {
					System.Windows.Controls.DockPanel row = new() { Margin = new Thickness(0, 0, 0, 6) };
					System.Windows.Controls.TextBlock kTb = new() {
						Text = kv.Key,
						Width = 120,
						FontSize = 12,
						FontWeight = FontWeights.SemiBold,
					};
					System.Windows.Controls.DockPanel.SetDock(kTb, System.Windows.Controls.Dock.Left);
					_ = row.Children.Add(kTb);
					_ = row.Children.Add(new System.Windows.Controls.TextBlock {
						Text = kv.Value,
						FontSize = 12,
						TextWrapping = TextWrapping.Wrap,
					});
					_ = kvPanel.Children.Add(row);
				}
				ActivePluginPreviewView = kvPanel;
			} else {
				ActivePluginPreviewView = null;
			}
		} else {
			ActivePluginPreviewView = null;
		}

		ActiveKind = snap.Kind;
		RaisePdfNavigationProperties();
		ImageDataChanged?.Invoke(snap.ImageData, preserveImageViewport);
		TabularDataChanged?.Invoke(snap.TabularData);
		MediaDataChanged?.Invoke(snap.MediaData);
		RawTextReloaded?.Invoke();
		RaisePropertyChanged(nameof(CopyImageButtonVisibility));
		RaisePropertyChanged(nameof(GifControlsVisibility));
		RaisePropertyChanged(nameof(RawToggleButtonLabel));
		RaisePropertyChanged(nameof(RawToggleButtonIcon));
		RaisePropertyChanged(nameof(RawToggleButtonTooltip));
	}

	private void ResetToEmptyState() {
		activeSnapshotFullPath = null;
		HeaderNativeIcon = null;
		HeaderIcon = IconNameEnum.Eye_Regular;
		HeaderIconBrush = FileNameColorFilterService.Instance.GetFrozenBrush(
			ThemeManager.Instance.IsDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(102, 112, 133)
		);
		HeaderTitle = AppStrings.PreviewPane_PanelTitle;
		SubtitleMeta = string.Empty;
		LineNumbersGutter = string.Empty;
		OverrideSyntaxLanguageId = null;
		DetectedSyntaxLanguageId = "plaintext";
		RawTextContent = string.Empty;
		BinaryHexBytes = [];
		HexSelectionSummary = string.Empty;
		IsTruncated = false;
		CanLoadMore = false;
		IsLoadingMore = false;
		LoadedBytes = 0;
		TotalFileBytes = 0;
		LoadedLineCount = 0;
		currentRequestedHexBytes = FilePreviewService.GetConfiguredBinaryHexStepBytes();
		currentRequestedTextBytes = FilePreviewService.DefaultTextPreviewBytes;
		currentRequestedTextLines = FilePreviewService.DefaultTextPreviewLines;
		MarkdownItems = [];
		JsonData = null;
		FontData = null;
		ArchiveData = null;
		PdfPageCount = 0;
		PdfCurrentPage = 0;
		CurrentImageData = null;
		PreviewBitmap = null;
		IsAnimatedGif = false;
		IsGifPlaying = false;
		GifCurrentFrame = 1;
		GifFrameCount = 1;
		KeyValueProperties = [];
		ReferencedAssemblies = [];
		ErrorText = string.Empty;
		MediaPlaybackError = null;
		IsMediaLoading = false;
		IsMediaPlaying = false;
		MediaPositionSeconds = 0.0;
		MediaDurationSeconds = 0.0;
		MediaData = null;
		ActiveKind = FilePreviewKind.None;
		ImageDataChanged?.Invoke(null, false);
		TabularDataChanged?.Invoke(null);
		MediaStopRequested?.Invoke();
	}

	private void UpdateHeaderIconForEntry(in FileEntry entry) {
		bool isDark = ThemeManager.Instance.IsDark;
		FileIconVisual visual = FileIconService.Instance.ResolveVisual(in entry, autoQueueNativeIcon: true);
		HeaderNativeIcon = visual.NativeIcon;
		HeaderIcon = visual.FallbackIcon;
		Color tint = visual.TintKind switch {
			FileIconTintKind.Folder => isDark ? Color.FromRgb(245, 176, 65) : Color.FromRgb(217, 138, 0),
			FileIconTintKind.Drive or FileIconTintKind.Code => isDark ? Color.FromRgb(96, 165, 250) : Color.FromRgb(37, 99, 235),
			FileIconTintKind.Executable => isDark ? Color.FromRgb(224, 126, 141) : Color.FromRgb(190, 24, 93),
			FileIconTintKind.Media => isDark ? Color.FromRgb(249, 115, 22) : Color.FromRgb(194, 65, 12),
			_ => isDark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 84, 103),
		};
		HeaderIconBrush = visual.CustomFallbackBrush ?? FileNameColorFilterService.Instance.GetFrozenBrush(tint);
	}

	private void OnNativeIconsLoaded(IReadOnlyList<string> loadedPaths) {
		if (!hasPendingEntry || pendingOrCurrentEntry is not FileEntry current || loadedPaths.Count == 0) {
			return;
		}
		bool matched = false;
		for (int i = 0; i < loadedPaths.Count; i++) {
			if (string.Equals(loadedPaths[i], current.FullPath, StringComparison.OrdinalIgnoreCase)) {
				matched = true;
				break;
			}
		}
		if (!matched) {
			return;
		}

		System.Windows.Threading.Dispatcher? uiDisp = Application.Current?.Dispatcher;
		if (uiDisp is not null && !uiDisp.CheckAccess()) {
			_ = uiDisp.BeginInvoke(() => {
				if (hasPendingEntry && pendingOrCurrentEntry is FileEntry latest
					&& string.Equals(latest.FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase)) {
					UpdateHeaderIconForEntry(in latest);
				}
			});
			return;
		}
		UpdateHeaderIconForEntry(in current);
	}

	private async Task ChangePdfPageAsync(int targetPage) {
		if (pendingOrCurrentEntry is not FileEntry entry || targetPage < 1 || targetPage > PdfPageCount) {
			return;
		}

		CancellationTokenSource cts = new();
		CancellationToken token = cts.Token;
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, cts);
		if (prev is not null) {
			try {
				await prev.CancelAsync();
			} catch {
			}
		}

		try {
			FilePreviewSnapshot snap = await FilePreviewService.Instance.BuildPdfPagePreviewAsync(entry, targetPage, token);
			if (token.IsCancellationRequested) {
				return;
			}
			ApplySnapshot(snap, preserveRawSourceToggle: false, preserveImageViewport: true);
		} catch (OperationCanceledException) {
		}
	}

	private void RaisePdfNavigationProperties() {
		RaisePropertyChanged(nameof(PdfPageIndicatorText));
		RaisePropertyChanged(nameof(CanGoPreviousPdfPage));
		RaisePropertyChanged(nameof(CanGoNextPdfPage));
		RaisePropertyChanged(nameof(PdfPagerVisibility));
		PreviousPdfPageCommand.RaiseCanExecuteChanged();
		NextPdfPageCommand.RaiseCanExecuteChanged();
	}

	private void RaiseModeVisibilities() {
		RaisePropertyChanged(nameof(HeaderSwitcherDividerVisibility));
		RaisePropertyChanged(nameof(PreviewHeaderTitleVisibility));
		RaisePropertyChanged(nameof(EmptySelectionVisibility));
		RaisePropertyChanged(nameof(TextCodeViewVisibility));
		RaisePropertyChanged(nameof(BinaryHexViewVisibility));
		RaisePropertyChanged(nameof(ArchiveManifestViewVisibility));
		RaisePropertyChanged(nameof(BinaryHexFooterVisibility));
		RaisePropertyChanged(nameof(MarkdownViewVisibility));
		RaisePropertyChanged(nameof(CsvTableViewVisibility));
		RaisePropertyChanged(nameof(StructuredJsonViewVisibility));
		RaisePropertyChanged(nameof(FontSpecimenViewVisibility));
		RaisePropertyChanged(nameof(ImageViewVisibility));
		RaisePropertyChanged(nameof(KeyValueInspectorVisibility));
		RaisePropertyChanged(nameof(ErrorViewVisibility));
		RaisePropertyChanged(nameof(PluginCustomPreviewVisibility));
		RaisePropertyChanged(nameof(RawToggleVisibility));
		RaisePropertyChanged(nameof(CopyTextButtonVisibility));
		RaisePropertyChanged(nameof(TextWordWrapToggleVisibility));
		RaisePropertyChanged(nameof(SyntaxLanguageSelectorVisibility));
		RaisePropertyChanged(nameof(PreviewFindButtonVisibility));
		RaisePropertyChanged(nameof(ImageToolbarVisibility));
		RaisePropertyChanged(nameof(CopyImageButtonVisibility));
		RaisePropertyChanged(nameof(GifControlsVisibility));
		RaisePropertyChanged(nameof(PdfPagerVisibility));
		RaisePropertyChanged(nameof(MediaViewVisibility));
		RaisePropertyChanged(nameof(MediaVideoStageVisibility));
		RaisePropertyChanged(nameof(MediaAudioStageVisibility));
		RaisePropertyChanged(nameof(MediaControlsVisibility));
		RaisePropertyChanged(nameof(MediaVideoStatusVisibility));
		RaisePropertyChanged(nameof(MediaAudioStatusVisibility));
		RaisePropertyChanged(nameof(OpenExternalMediaButtonVisibility));
		RaiseTruncationProperties();
	}

	private void CancelActiveLoad() {
		StopRapidSwitchDebounceTimer();
		CancellationTokenSource? prev = Interlocked.Exchange(ref loadCts, null);
		if (prev is not null) {
			try {
				prev.Cancel();
			} catch {
			}
		}
	}

	public void Dispose() {
		CancelActiveLoad();
		PluginManagerService.Instance.DockPanelsChanged -= OnPluginDockPanelsChanged;
		FileIconService.Instance.NativeIconsLoaded -= OnNativeIconsLoaded;
		GitSubPane.Dispose();
	}
}
