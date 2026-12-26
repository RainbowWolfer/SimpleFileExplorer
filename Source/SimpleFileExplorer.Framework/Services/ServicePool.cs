using MapsterMapper;
using RW.Base.WPF.Configs;
using RW.Base.WPF.Events;
using SimpleFileExplorer.Framework.Configs;
using SimpleFileExplorer.Framework.Mappers;

namespace SimpleFileExplorer.Framework.Services;

/// <summary>无容器模式静态服务入口。</summary>
public static class ServicePool {
	public static IEventAggregator EventAggregator => RW.Base.WPF.Events.EventAggregator.Current;

	public static IMapper? Mapper { get; private set; }

	public static void Initialize() {
		SimpleFileExplorer.Framework.Configs.FolderConfig.Initialize();
		EnumDisplayService.Initialize();
	}

	public static IMapper GetOrCreateMapper() {
		if (Mapper is not null) {
			return Mapper;
		}

		MapperConfig mapperConfig = new();
		mapperConfig.ApplyRegister([new FrameworkMapper()]);
		_ = mapperConfig.TryCompile(out _);
		Mapper = mapperConfig.CreateMapper();
		return Mapper;
	}
}
