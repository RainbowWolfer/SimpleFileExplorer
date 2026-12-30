using RW.Icons;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SimpleFileExplorer.Framework.Configs;

public enum ThumbnailStretchMode : byte {
	/// <summary>等比裁剪铺满（StretchToFill / AspectFill）：保持原比例不变形，居中裁去多余边缘铺满整个缩略图框（默认）。</summary>
	UniformToFill = 0,

	/// <summary>等比完整适应：完整显示整张图片，比例不一致时留底色边。</summary>
	Uniform = 1,

	/// <summary>非等比拉伸铺满（Stretch）：强制拉伸宽高填满缩略图框。</summary>
	Fill = 2,

	/// <summary>仅缩小不放大：大图等比缩小，小图标保持 1:1 原始像素居中不放大。</summary>
	ScaleDown = 3,
}

public enum UiDensityPreset : byte {
	UltraCompact = 0,
	Compact = 1,
	Standard = 2,
	TouchSpacious = 3,
	Custom = 4,
}

public enum BreadcrumbSeparatorStyle : byte {
	ChevronIcon = 0,
	Slash = 1,
	Backslash = 2,
	SingleAngle = 3,
	DoubleAngle = 4,
	AsciiGreater = 5,
	Triangle = 6,
	Arrow = 7,
	Dot = 8,
	CustomText = 9,
}

/// <summary>
/// 软件全局与五大分区的内外边距 / 行高定量配置模型。
/// 所有数值字段均开放直接整数输入（允许 0 与负数，如 0px 贴边照片墙、-1px 共边、-2px 极致行距），
/// 最终几何渲染由 Effective* 计算属性提供物理像素安全下限以防止 WPF 非法尺寸异常。
/// </summary>
public sealed class UiSpacingSettingsModel {
	public UiDensityPreset Preset { get; set; } = UiDensityPreset.Compact;

	// ==================== 1. 顶栏标签页、地址工具栏与底部状态栏 ====================

	public int TabStripHeight { get; set; } = 32;

	public int TabItemHorizontalPadding { get; set; } = 8;

	public int TabItemGap { get; set; } = 2;

	public int ToolbarHeight { get; set; } = 34;

	public int ToolbarHorizontalPadding { get; set; } = 6;

	public int ToolbarButtonSize { get; set; } = 26;

	public int AddressBarHeight { get; set; } = 26;

	public BreadcrumbSeparatorStyle BreadcrumbSeparatorStyle { get; set; } = BreadcrumbSeparatorStyle.ChevronIcon;

	public string BreadcrumbCustomSeparator { get; set; } = ">";

	public int BreadcrumbSeparatorSize { get; set; } = 12;

	public int BreadcrumbSeparatorMargin { get; set; } = 0;

	public int BreadcrumbSeparatorPadding { get; set; } = 3;

	public int BreadcrumbSegmentHorizontalPadding { get; set; } = 6;

	public int StatusBarHeight { get; set; } = 24;

	public int StatusBarHorizontalPadding { get; set; } = 8;

	// ==================== 2. 左侧目录树 ====================

	public int TreeRowHeight { get; set; } = 24;

	public int TreeIndentStep { get; set; } = 14;

	public int TreeOuterVerticalPadding { get; set; } = 3;

	public int TreeRowHorizontalInset { get; set; } = 3;

	// ==================== 3. 详细信息表格 ====================

	public int DetailsHeaderHeight { get; set; } = 26;

	/// <summary>在字号基础上附加的行垂直总间距（允许 0 或负数如 -2 以极致压缩行高）。</summary>
	public int DetailsRowVerticalPadding { get; set; } = 10;

	public int DetailsCellHorizontalPadding { get; set; } = 6;

	// ==================== 4. 缩略图网格 ====================

	public int ThumbnailOuterPadding { get; set; } = 8;

	/// <summary>卡片行列间距（支持 0 无缝拼接或 -1 共边叠合）。</summary>
	public int ThumbnailCardGap { get; set; } = 6;

	/// <summary>卡片内部缩略图框内衬（支持 0 实现无边框贴边照片墙）。</summary>
	public int ThumbnailCardInnerPadding { get; set; } = 3;

	public int ThumbnailTitleTopSpacing { get; set; } = 3;

	// ==================== 5. “此电脑”视图 ====================

	public int ThisPcRowHeight { get; set; } = 50;

	public int ThisPcOuterPadding { get; set; } = 10;

	public int ThisPcTileGap { get; set; } = 6;

	// ==================== 渲染安全几何计算（保留 0 与负数效果，仅兜底最终物理尺寸 >= 1） ====================

	public double EffectiveTabStripHeight => Math.Clamp(TabStripHeight, 22, 64);

	public double EffectiveToolbarHeight => Math.Clamp(ToolbarHeight, 24, 68);

	public double EffectiveToolbarButtonSize => Math.Clamp(ToolbarButtonSize, 20, Math.Max(20, (int)EffectiveToolbarHeight - 2));

	public double EffectiveAddressBarHeight => Math.Clamp(AddressBarHeight, 20, Math.Max(20, (int)EffectiveToolbarHeight - 2));

	public int EffectiveBreadcrumbSeparatorSize {
		get {
			int clamped = Math.Clamp(BreadcrumbSeparatorSize, 10, 20);
			return (clamped & 1) == 0 ? clamped : clamped + 1;
		}
	}

	public bool UseVectorBreadcrumbSeparator => BreadcrumbSeparatorStyle == BreadcrumbSeparatorStyle.ChevronIcon;

	public string ResolveBreadcrumbSeparatorText() {
		return BreadcrumbSeparatorStyle switch {
			BreadcrumbSeparatorStyle.Slash => "/",
			BreadcrumbSeparatorStyle.Backslash => "\\",
			BreadcrumbSeparatorStyle.SingleAngle => "›",
			BreadcrumbSeparatorStyle.DoubleAngle => "»",
			BreadcrumbSeparatorStyle.AsciiGreater => ">",
			BreadcrumbSeparatorStyle.Triangle => "▸",
			BreadcrumbSeparatorStyle.Arrow => "→",
			BreadcrumbSeparatorStyle.Dot => "•",
			BreadcrumbSeparatorStyle.CustomText => string.IsNullOrWhiteSpace(BreadcrumbCustomSeparator)
				? ">"
				: BreadcrumbCustomSeparator.Trim(),
			_ => ">",
		};
	}

	public double EffectiveStatusBarHeight => Math.Clamp(StatusBarHeight, 18, 52);

	public double EffectiveTreeRowHeight => Math.Clamp(TreeRowHeight, 16, 56);

	public double EffectiveTreeIndentStep => Math.Clamp(TreeIndentStep, 0, 48);

	public double EffectiveDetailsHeaderHeight => Math.Clamp(DetailsHeaderHeight, 18, 56);

	public double ComputeEffectiveDetailsRowHeight(int listFontSize) {
		int clampedFont = Math.Clamp(listFontSize, 12, 24) & ~1;
		return Math.Clamp(clampedFont + DetailsRowVerticalPadding, Math.Max(14, clampedFont), 72);
	}

	public double EffectiveThisPcRowHeight => Math.Clamp(ThisPcRowHeight, 36, 96);

	public UiSpacingSettingsModel Clone() {
		return new UiSpacingSettingsModel {
			Preset = Preset,
			TabStripHeight = TabStripHeight,
			TabItemHorizontalPadding = TabItemHorizontalPadding,
			TabItemGap = TabItemGap,
			ToolbarHeight = ToolbarHeight,
			ToolbarHorizontalPadding = ToolbarHorizontalPadding,
			ToolbarButtonSize = ToolbarButtonSize,
			AddressBarHeight = AddressBarHeight,
			BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle,
			BreadcrumbCustomSeparator = BreadcrumbCustomSeparator,
			BreadcrumbSeparatorSize = BreadcrumbSeparatorSize,
			BreadcrumbSeparatorMargin = BreadcrumbSeparatorMargin,
			BreadcrumbSeparatorPadding = BreadcrumbSeparatorPadding,
			BreadcrumbSegmentHorizontalPadding = BreadcrumbSegmentHorizontalPadding,
			StatusBarHeight = StatusBarHeight,
			StatusBarHorizontalPadding = StatusBarHorizontalPadding,
			TreeRowHeight = TreeRowHeight,
			TreeIndentStep = TreeIndentStep,
			TreeOuterVerticalPadding = TreeOuterVerticalPadding,
			TreeRowHorizontalInset = TreeRowHorizontalInset,
			DetailsHeaderHeight = DetailsHeaderHeight,
			DetailsRowVerticalPadding = DetailsRowVerticalPadding,
			DetailsCellHorizontalPadding = DetailsCellHorizontalPadding,
			ThumbnailOuterPadding = ThumbnailOuterPadding,
			ThumbnailCardGap = ThumbnailCardGap,
			ThumbnailCardInnerPadding = ThumbnailCardInnerPadding,
			ThumbnailTitleTopSpacing = ThumbnailTitleTopSpacing,
			ThisPcRowHeight = ThisPcRowHeight,
			ThisPcOuterPadding = ThisPcOuterPadding,
			ThisPcTileGap = ThisPcTileGap,
		};
	}

	public static UiSpacingSettingsModel CreateForPreset(UiDensityPreset preset) {
		UiSpacingSettingsModel m = new() { Preset = preset == UiDensityPreset.Custom ? UiDensityPreset.Compact : preset };
		m.ApplyPresetInPlace(m.Preset);
		return m;
	}

	public void ApplyPresetInPlace(UiDensityPreset preset) {
		switch (preset) {
			case UiDensityPreset.UltraCompact:
				Preset = UiDensityPreset.UltraCompact;
				TabStripHeight = 28;
				TabItemHorizontalPadding = 6;
				TabItemGap = 1;
				ToolbarHeight = 30;
				ToolbarHorizontalPadding = 4;
				ToolbarButtonSize = 24;
				AddressBarHeight = 23;
				BreadcrumbSeparatorSize = 10;
				BreadcrumbSeparatorMargin = -1;
				BreadcrumbSeparatorPadding = 2;
				BreadcrumbSegmentHorizontalPadding = 4;
				StatusBarHeight = 22;
				StatusBarHorizontalPadding = 6;
				TreeRowHeight = 21;
				TreeIndentStep = 12;
				TreeOuterVerticalPadding = 1;
				TreeRowHorizontalInset = 1;
				DetailsHeaderHeight = 22;
				DetailsRowVerticalPadding = 6;
				DetailsCellHorizontalPadding = 4;
				ThumbnailOuterPadding = 4;
				ThumbnailCardGap = 3;
				ThumbnailCardInnerPadding = 1;
				ThumbnailTitleTopSpacing = 2;
				ThisPcRowHeight = 44;
				ThisPcOuterPadding = 6;
				ThisPcTileGap = 4;
				break;

			case UiDensityPreset.Standard:
				Preset = UiDensityPreset.Standard;
				TabStripHeight = 36;
				TabItemHorizontalPadding = 10;
				TabItemGap = 3;
				ToolbarHeight = 40;
				ToolbarHorizontalPadding = 8;
				ToolbarButtonSize = 28;
				AddressBarHeight = 28;
				BreadcrumbSeparatorSize = 12;
				BreadcrumbSeparatorMargin = 2;
				BreadcrumbSeparatorPadding = 4;
				BreadcrumbSegmentHorizontalPadding = 8;
				StatusBarHeight = 28;
				StatusBarHorizontalPadding = 12;
				TreeRowHeight = 28;
				TreeIndentStep = 16;
				TreeOuterVerticalPadding = 6;
				TreeRowHorizontalInset = 6;
				DetailsHeaderHeight = 30;
				DetailsRowVerticalPadding = 14;
				DetailsCellHorizontalPadding = 8;
				ThumbnailOuterPadding = 12;
				ThumbnailCardGap = 10;
				ThumbnailCardInnerPadding = 5;
				ThumbnailTitleTopSpacing = 5;
				ThisPcRowHeight = 58;
				ThisPcOuterPadding = 14;
				ThisPcTileGap = 10;
				break;

			case UiDensityPreset.TouchSpacious:
				Preset = UiDensityPreset.TouchSpacious;
				TabStripHeight = 42;
				TabItemHorizontalPadding = 13;
				TabItemGap = 4;
				ToolbarHeight = 46;
				ToolbarHorizontalPadding = 10;
				ToolbarButtonSize = 34;
				AddressBarHeight = 32;
				BreadcrumbSeparatorSize = 14;
				BreadcrumbSeparatorMargin = 3;
				BreadcrumbSeparatorPadding = 5;
				BreadcrumbSegmentHorizontalPadding = 10;
				StatusBarHeight = 32;
				StatusBarHorizontalPadding = 14;
				TreeRowHeight = 34;
				TreeIndentStep = 18;
				TreeOuterVerticalPadding = 8;
				TreeRowHorizontalInset = 8;
				DetailsHeaderHeight = 34;
				DetailsRowVerticalPadding = 18;
				DetailsCellHorizontalPadding = 10;
				ThumbnailOuterPadding = 16;
				ThumbnailCardGap = 14;
				ThumbnailCardInnerPadding = 6;
				ThumbnailTitleTopSpacing = 6;
				ThisPcRowHeight = 64;
				ThisPcOuterPadding = 18;
				ThisPcTileGap = 14;
				break;

			default:
				Preset = UiDensityPreset.Compact;
				TabStripHeight = 32;
				TabItemHorizontalPadding = 8;
				TabItemGap = 2;
				ToolbarHeight = 34;
				ToolbarHorizontalPadding = 6;
				ToolbarButtonSize = 26;
				AddressBarHeight = 26;
				BreadcrumbSeparatorSize = 12;
				BreadcrumbSeparatorMargin = 0;
				BreadcrumbSeparatorPadding = 3;
				BreadcrumbSegmentHorizontalPadding = 6;
				StatusBarHeight = 24;
				StatusBarHorizontalPadding = 8;
				TreeRowHeight = 24;
				TreeIndentStep = 14;
				TreeOuterVerticalPadding = 3;
				TreeRowHorizontalInset = 3;
				DetailsHeaderHeight = 26;
				DetailsRowVerticalPadding = 10;
				DetailsCellHorizontalPadding = 6;
				ThumbnailOuterPadding = 8;
				ThumbnailCardGap = 6;
				ThumbnailCardInnerPadding = 3;
				ThumbnailTitleTopSpacing = 3;
				ThisPcRowHeight = 50;
				ThisPcOuterPadding = 10;
				ThisPcTileGap = 6;
				break;
		}
	}

	public void NormalizeInPlace() {
		// 仅限制极端溢出（如 +-500），完整保留用户输入的 0 与常规负值（如 -2、-4、-8）
		TabStripHeight = Math.Clamp(TabStripHeight, 20, 80);
		TabItemHorizontalPadding = Math.Clamp(TabItemHorizontalPadding, -12, 48);
		TabItemGap = Math.Clamp(TabItemGap, -8, 32);
		ToolbarHeight = Math.Clamp(ToolbarHeight, 22, 84);
		ToolbarHorizontalPadding = Math.Clamp(ToolbarHorizontalPadding, -16, 64);
		ToolbarButtonSize = Math.Clamp(ToolbarButtonSize, 18, 56);
		AddressBarHeight = Math.Clamp(AddressBarHeight, 18, 56);
		if (!Enum.IsDefined(BreadcrumbSeparatorStyle)) {
			BreadcrumbSeparatorStyle = BreadcrumbSeparatorStyle.ChevronIcon;
		}
		string trimmedSep = string.IsNullOrWhiteSpace(BreadcrumbCustomSeparator) ? ">" : BreadcrumbCustomSeparator.Trim();
		BreadcrumbCustomSeparator = trimmedSep.Length > 8 ? trimmedSep[..8] : trimmedSep;
		int clampedSepSize = Math.Clamp(BreadcrumbSeparatorSize, 10, 20);
		BreadcrumbSeparatorSize = (clampedSepSize & 1) == 0 ? clampedSepSize : clampedSepSize + 1;
		BreadcrumbSeparatorMargin = Math.Clamp(BreadcrumbSeparatorMargin, -8, 24);
		BreadcrumbSeparatorPadding = Math.Clamp(BreadcrumbSeparatorPadding, 0, 20);
		BreadcrumbSegmentHorizontalPadding = Math.Clamp(BreadcrumbSegmentHorizontalPadding, 0, 24);
		StatusBarHeight = Math.Clamp(StatusBarHeight, 16, 60);
		StatusBarHorizontalPadding = Math.Clamp(StatusBarHorizontalPadding, -12, 64);
		TreeRowHeight = Math.Clamp(TreeRowHeight, 16, 60);
		TreeIndentStep = Math.Clamp(TreeIndentStep, -8, 48);
		TreeOuterVerticalPadding = Math.Clamp(TreeOuterVerticalPadding, -16, 48);
		TreeRowHorizontalInset = Math.Clamp(TreeRowHorizontalInset, -16, 48);
		DetailsHeaderHeight = Math.Clamp(DetailsHeaderHeight, 16, 64);
		DetailsRowVerticalPadding = Math.Clamp(DetailsRowVerticalPadding, -12, 48);
		DetailsCellHorizontalPadding = Math.Clamp(DetailsCellHorizontalPadding, -12, 48);
		ThumbnailOuterPadding = Math.Clamp(ThumbnailOuterPadding, -24, 64);
		ThumbnailCardGap = Math.Clamp(ThumbnailCardGap, -12, 64);
		ThumbnailCardInnerPadding = Math.Clamp(ThumbnailCardInnerPadding, -12, 32);
		ThumbnailTitleTopSpacing = Math.Clamp(ThumbnailTitleTopSpacing, -12, 24);
		ThisPcRowHeight = Math.Clamp(ThisPcRowHeight, 32, 120);
		ThisPcOuterPadding = Math.Clamp(ThisPcOuterPadding, -16, 64);
		ThisPcTileGap = Math.Clamp(ThisPcTileGap, -12, 64);
	}
}

public enum SystemTreeFolderKind : byte {
	Desktop = 0,
	Documents = 1,
	Downloads = 2,
	OneDrive = 3,
	UserProfile = 4,
	Pictures = 5,
	Videos = 6,
	Music = 7,
}

/// <summary>
/// 挂载在左侧目录树“此电脑”盘符上方的可配置系统目录项（对齐图 2：桌面 / 文档 / 下载 / OneDrive / 用户目录等）。
/// </summary>
public sealed class SystemTreeEntryConfigModel {
	private static readonly Guid DownloadsKnownFolderGuid = new("374DE290-123F-4565-9164-39C4925E467B");
	private static readonly Guid OneDriveKnownFolderGuid = new("A52BBA46-E9E1-435F-B3D9-28D9F864C522");

	public SystemTreeFolderKind Kind { get; set; }

	public bool IsEnabled { get; set; } = true;

	public SystemTreeEntryConfigModel Clone() => new() {
		Kind = Kind,
		IsEnabled = IsEnabled,
	};

	public static List<SystemTreeEntryConfigModel> CreateDefaultEntries() {
		return [
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.OneDrive, IsEnabled = false },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.UserProfile, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Desktop, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Documents, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Downloads, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Pictures, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Videos, IsEnabled = true },
			new SystemTreeEntryConfigModel { Kind = SystemTreeFolderKind.Music, IsEnabled = true },
		];
	}

	public static List<SystemTreeEntryConfigModel> NormalizeEntries(List<SystemTreeEntryConfigModel>? raw) {
		List<SystemTreeEntryConfigModel> defaults = CreateDefaultEntries();
		if (raw is null || raw.Count == 0) {
			return defaults;
		}

		List<SystemTreeEntryConfigModel> result = new(defaults.Count);
		HashSet<SystemTreeFolderKind> seen = [];
		foreach (SystemTreeEntryConfigModel item in raw) {
			if (item is not null && Enum.IsDefined(item.Kind) && seen.Add(item.Kind)) {
				result.Add(new SystemTreeEntryConfigModel {
					Kind = item.Kind,
					IsEnabled = item.IsEnabled,
				});
			}
		}

		foreach (SystemTreeEntryConfigModel def in defaults) {
			if (seen.Add(def.Kind)) {
				result.Add(def);
			}
		}

		return result;
	}

	public static string GetSettingLabel(SystemTreeFolderKind kind) {
		return kind switch {
			SystemTreeFolderKind.Desktop => "桌面",
			SystemTreeFolderKind.Documents => "文档",
			SystemTreeFolderKind.Downloads => "下载",
			SystemTreeFolderKind.OneDrive => "OneDrive 云盘目录",
			SystemTreeFolderKind.UserProfile => $"用户主目录 ({ResolveUserProfileDisplayName()})",
			SystemTreeFolderKind.Pictures => "图片",
			SystemTreeFolderKind.Videos => "视频",
			SystemTreeFolderKind.Music => "音乐",
			_ => kind.ToString(),
		};
	}

	public static string GetTreeDisplayTitle(SystemTreeFolderKind kind) {
		return kind switch {
			SystemTreeFolderKind.Desktop => "桌面",
			SystemTreeFolderKind.Documents => "文档",
			SystemTreeFolderKind.Downloads => "下载",
			SystemTreeFolderKind.OneDrive => "OneDrive",
			SystemTreeFolderKind.UserProfile => ResolveUserProfileDisplayName(),
			SystemTreeFolderKind.Pictures => "图片",
			SystemTreeFolderKind.Videos => "视频",
			SystemTreeFolderKind.Music => "音乐",
			_ => kind.ToString(),
		};
	}

	public static IconNameEnum GetIcon(SystemTreeFolderKind kind) {
		return kind switch {
			SystemTreeFolderKind.Desktop => IconNameEnum.Desktop_Regular,
			SystemTreeFolderKind.Documents => IconNameEnum.Document_Regular,
			SystemTreeFolderKind.Downloads => IconNameEnum.ArrowDownload_Regular,
			SystemTreeFolderKind.OneDrive => IconNameEnum.Cloud_Regular,
			SystemTreeFolderKind.UserProfile => IconNameEnum.Person_Regular,
			SystemTreeFolderKind.Pictures => IconNameEnum.Image_Regular,
			SystemTreeFolderKind.Videos => IconNameEnum.Video_Regular,
			SystemTreeFolderKind.Music => IconNameEnum.MusicNote2_Regular,
			_ => IconNameEnum.Folder_Regular,
		};
	}

	public static string? TryResolvePhysicalPath(SystemTreeFolderKind kind) {
		try {
			string? raw = kind switch {
				SystemTreeFolderKind.Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
				SystemTreeFolderKind.Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
				SystemTreeFolderKind.Downloads => ResolveDownloadsFolderPath(),
				SystemTreeFolderKind.OneDrive => ResolveOneDriveFolderPath(),
				SystemTreeFolderKind.UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
				SystemTreeFolderKind.Pictures => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
				SystemTreeFolderKind.Videos => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
				SystemTreeFolderKind.Music => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
				_ => null,
			};
			if (string.IsNullOrWhiteSpace(raw)) {
				return null;
			}
			string normalized = FileSystem.ExplorerLocation.NormalizeLocalPath(raw);
			return normalized.Length > 0 && Directory.Exists(normalized) ? normalized : null;
		} catch (Exception ex) {
			Debug.WriteLine(ex);
			return null;
		}
	}

	private static string ResolveUserProfileDisplayName() {
		try {
			string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			if (!string.IsNullOrWhiteSpace(profile)) {
				string leaf = Path.GetFileName(profile.TrimEnd('\\', '/'));
				if (!string.IsNullOrWhiteSpace(leaf)) {
					return leaf;
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		return string.IsNullOrWhiteSpace(Environment.UserName) ? "用户目录" : Environment.UserName;
	}

	private static string? ResolveOneDriveFolderPath() {
		// 优先走 Windows Known Folder (FOLDERID_SkyDrive)，精准感知用户迁至其他磁盘的 OneDrive 目录
		try {
			int hr = SHGetKnownFolderPath(in OneDriveKnownFolderGuid, 0, nint.Zero, out nint pszPath);
			if (hr == 0 && pszPath != nint.Zero) {
				try {
					string? known = Marshal.PtrToStringUni(pszPath);
					if (!string.IsNullOrWhiteSpace(known) && Directory.Exists(known)) {
						return known;
					}
				} finally {
					Marshal.FreeCoTaskMem(pszPath);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		string? env = Environment.GetEnvironmentVariable("OneDriveConsumer");
		if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) {
			return env;
		}
		env = Environment.GetEnvironmentVariable("OneDrive");
		if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) {
			return env;
		}
		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (!string.IsNullOrWhiteSpace(profile)) {
			string candidate = Path.Combine(profile, "OneDrive");
			if (Directory.Exists(candidate)) {
				return candidate;
			}
		}
		return null;
	}

	private static string? ResolveDownloadsFolderPath() {
		try {
			int hr = SHGetKnownFolderPath(in DownloadsKnownFolderGuid, 0, nint.Zero, out nint pszPath);
			if (hr == 0 && pszPath != nint.Zero) {
				try {
					return Marshal.PtrToStringUni(pszPath);
				} finally {
					Marshal.FreeCoTaskMem(pszPath);
				}
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}

		string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "Downloads");
	}

	[DllImport("shell32.dll", ExactSpelling = true)]
	private static extern int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);
}
