using Riok.Mapperly.Abstractions;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.FileSystem;
using System.Collections.Generic;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>
/// 基于 <c>Riok.Mapperly</c> 的编译期配置模型深拷贝与属性同步映射器（零运行时反射、零启动开销）：
/// 新增配置字段时由编译器自动生成深拷贝逻辑，杜绝手写 <c>CopyFrom</c> / <c>Clone</c> 遗漏字段。
/// </summary>
[Mapper(UseDeepCloning = true, RequiredMappingStrategy = RequiredMappingStrategy.Target)]
public static partial class SettingsModelMapper {
	[MapperIgnoreTarget(nameof(AppSettingsModel.ItemContextMenuPlacements))]
	public static partial AppSettingsModel CloneCore(AppSettingsModel source);

	[MapperIgnoreTarget(nameof(AppSettingsModel.ItemContextMenuPlacements))]
	public static partial void CopyToCore(AppSettingsModel source, AppSettingsModel target);

	public static partial UiSpacingSettingsModel Clone(UiSpacingSettingsModel source);

	public static partial void CopyTo(UiSpacingSettingsModel source, UiSpacingSettingsModel target);

	public static partial ThumbnailSizePresetModel Clone(ThumbnailSizePresetModel source);

	public static partial SystemTreeEntryConfigModel Clone(SystemTreeEntryConfigModel source);

	public static partial ColorFilterRuleModel Clone(ColorFilterRuleModel source);

	public static partial CustomHideRuleModel Clone(CustomHideRuleModel source);

	public static partial CustomIconRuleModel Clone(CustomIconRuleModel source);

	public static partial CustomQuickToolModel Clone(CustomQuickToolModel source);

	public static partial TabWorkspaceSnapshotModel Clone(TabWorkspaceSnapshotModel source);

	public static partial DefaultFolderViewModel Clone(DefaultFolderViewModel source);

	public static partial FolderViewRuleModel Clone(FolderViewRuleModel source);

	public static partial ShortcutBindingModel Clone(ShortcutBindingModel source);

	public static partial PathAliasModel Clone(PathAliasModel source);

	private static ColumnStateSnapshot CloneColumnState(ColumnStateSnapshot source) =>
		new(source.Kind, source.Width, source.IsVisible);

	private static List<string> CloneStringList(List<string>? source) =>
		source is { Count: > 0 } ? [.. source] : [];
}
