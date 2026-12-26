using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.Interfaces;


/// <summary> 设置服务基础接口，提供读取、保存和默认模型获取等操作 </summary>
public interface ISettingsServiceBase<T> {
	/// <summary> 获取配置参数模型，一定非空 </summary>
	T Model { get; }

	/// <summary> 获取一个默认的配置模型实例（当配置文件不存在或解析失败时使用） </summary>
	T GetDefaultModel();

	/// <summary> 设置文件的完整路径（用于保存和加载） </summary>
	string FilePath { get; }

	/// <summary> 同步加载配置文件并更新 <see cref="Model"/> </summary>
	void LoadSettings();

	/// <summary> 异步加载配置文件并更新 <see cref="Model"/> </summary>
	Task LoadSettingsAsync();

	/// <summary> 同步保存当前 <see cref="Model"/> 到配置文件 </summary>
	void SaveSettings();

	/// <summary> 异步保存当前 <see cref="Model"/> 到配置文件 </summary>
	Task SaveSettingsAsync();

}