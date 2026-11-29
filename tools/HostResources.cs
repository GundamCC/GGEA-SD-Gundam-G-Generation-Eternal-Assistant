using System.Reflection;

// 仅供 SDK 生成 Windows 启动器图标和文件描述，发布版本在 GGEA.dll 与发行身份中记录。
[assembly: AssemblyTitle("GGEA")]
[assembly: AssemblyProduct("GGEA")]
[assembly: AssemblyDescription("GGEA Windows Launcher")]

// 以 WinExe 生成资源，保留 SDK 默认的 Windows 应用清单。此入口不进入分发包。
internal static class HostResources
{
    private static void Main() { }
}
