using SimpleFileExplorer.Strings;
using System;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Configs;

/// <summary>
/// 自定义缩略图尺寸预设（宽 × 高按图像区域尺寸定义，支持任意宽高比与名称配置）。
/// </summary>
public sealed class ThumbnailSizePresetModel {
	public const int MinDimension = 32;
	public const int MaxDimension = 1024;
	public const int DefaultWidth = 144;
	public const int DefaultHeight = 104;
	public const int MaxShortcutSlot = 3;

	public string Id { get; set; } = Guid.NewGuid().ToString("N");

	public string Name { get; set; } = string.Empty;

	public int Width { get; set; } = DefaultWidth;

	public int Height { get; set; } = DefaultHeight;

	/// <summary>绑定的缩略图快捷槽位：0 表示未绑定，1~3 对应快捷键「缩略图快捷槽位 1~3」。</summary>
	public int ShortcutSlot { get; set; } = 0;

	public string DisplayLabel =>
		string.IsNullOrWhiteSpace(Name)
			? $"{Width}×{Height} px"
			: $"{Name} {Width}×{Height} px";

	public static int ClampDimension(int value) => Math.Clamp(value, MinDimension, MaxDimension);

	/// <summary>
	/// 旧版单边尺寸迁移用：按历史 0.72 纵横比折算默认图像区域高度。
	/// </summary>
	public static int DeriveLegacyHeight(int width) =>
		ClampDimension((int)Math.Round(ClampDimension(width) * 0.72));

	public static int ResolveHeight(int width, int height) =>
		height > 0 ? ClampDimension(height) : DeriveLegacyHeight(width);

	public static string FormatDimensions(int width, int height) =>
		$"{ClampDimension(width)}×{ResolveHeight(width, height)} px";

	public static string FormatDimensionsCompact(int width, int height) =>
		$"{ClampDimension(width)}×{ResolveHeight(width, height)}";

	public void NormalizeInPlace() {
		if (string.IsNullOrWhiteSpace(Id)) {
			Id = Guid.NewGuid().ToString("N");
		}
		Name = (Name ?? string.Empty).Trim();
		Width = ClampDimension(Width <= 0 ? DefaultWidth : Width);
		Height = ResolveHeight(Width, Height);
		ShortcutSlot = Math.Clamp(ShortcutSlot, 0, MaxShortcutSlot);
	}

	public ThumbnailSizePresetModel Clone() => Services.SettingsModelMapper.Clone(this);

	public static List<ThumbnailSizePresetModel> CreateDefaultPresets() => [
		new ThumbnailSizePresetModel { Id = "preset-small", Name = AppStrings.ThumbPreset_Small, Width = 96, Height = 72 },
		new ThumbnailSizePresetModel { Id = "preset-standard", Name = AppStrings.ThumbPreset_Standard, Width = 144, Height = 104 },
		new ThumbnailSizePresetModel { Id = "preset-large", Name = AppStrings.ThumbPreset_Large, Width = 208, Height = 150 },
		new ThumbnailSizePresetModel { Id = "preset-xlarge", Name = AppStrings.ThumbPreset_XLarge, Width = 280, Height = 202 },
	];

	public static List<ThumbnailSizePresetModel> NormalizePresets(IReadOnlyList<ThumbnailSizePresetModel>? raw) {
		if (raw is null || raw.Count == 0) {
			return CreateDefaultPresets();
		}

		List<ThumbnailSizePresetModel> list = new(raw.Count);
		HashSet<string> seenIds = new(StringComparer.Ordinal);
		HashSet<int> usedSlots = [];
		foreach (ThumbnailSizePresetModel? item in raw) {
			if (item is null) {
				continue;
			}
			ThumbnailSizePresetModel copy = item.Clone();
			copy.NormalizeInPlace();
			if (!seenIds.Add(copy.Id)) {
				copy.Id = Guid.NewGuid().ToString("N");
				_ = seenIds.Add(copy.Id);
			}
			if (copy.ShortcutSlot > 0 && !usedSlots.Add(copy.ShortcutSlot)) {
				copy.ShortcutSlot = 0;
			}
			if (string.IsNullOrEmpty(copy.Name)) {
				copy.Name = $"{copy.Width}×{copy.Height}";
			}
			list.Add(copy);
		}

		return list.Count > 0 ? list : CreateDefaultPresets();
	}

	public static ThumbnailSizePresetModel? FindByShortcutSlot(
		IReadOnlyList<ThumbnailSizePresetModel> presets,
		int slot
	) {
		if (slot is < 1 or > MaxShortcutSlot) {
			return null;
		}
		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel p = presets[i];
			if (p.ShortcutSlot == slot) {
				return p;
			}
		}
		return null;
	}

	public static ThumbnailSizePresetModel? FindExactMatch(
		IReadOnlyList<ThumbnailSizePresetModel> presets,
		int width,
		int height
	) {
		int w = ClampDimension(width);
		int h = ResolveHeight(w, height);
		for (int i = 0; i < presets.Count; i++) {
			ThumbnailSizePresetModel p = presets[i];
			if (p.Width == w && p.Height == h) {
				return p;
			}
		}
		return null;
	}
}
