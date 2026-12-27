using System.Text.Json.Serialization;

namespace UupDist.Core;

/// <summary>
/// 配置 DTO 的 System.Text.Json 源生成器上下文。
/// 发布走 PublishTrimmed 单文件时，运行时反射序列化元数据可能被裁剪/禁用
/// （抛 "Reflection-based serialization has been disabled"）；用源生成器在编译期
/// 生成强类型元数据，不依赖反射，裁剪/AOT/反射禁用环境均可用。
/// </summary>
[JsonSerializable(typeof(AppSettingsDto))]
[JsonSerializable(typeof(List<StoreAppOption>))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
[JsonSerializable(typeof(PostSetupTask))]
[JsonSerializable(typeof(List<PostSetupTask>))]
public partial class AppSettingsJsonContext : JsonSerializerContext
{
}
