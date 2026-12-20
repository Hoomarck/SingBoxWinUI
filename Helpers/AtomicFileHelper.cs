using System.IO;
using System.Text;

namespace SingBoxWinUI.Helpers;

/// <summary>
/// 小型 JSON / 配置文件的原子落盘工具。
/// 先写同目录临时文件，再整文件替换目标：中途崩溃、断电或被杀进程时，
/// 原文件要么保持旧内容、要么是完整的新内容，不会留下写了一半的截断 JSON。
/// </summary>
internal static class AtomicFileHelper
{
    /// <summary>无 BOM 的 UTF-8，与项目里其他配置文件保持一致。</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 以 UTF-8（无 BOM）原子写入文本；父目录不存在时自动创建。
    /// 写入失败时异常照常抛给调用方，残留临时文件在 finally 中尽力清理。
    /// </summary>
    public static void WriteAllTextUtf8(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时文件必须和目标文件同目录：同卷内 File.Move 才是原子替换。
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);

            // overwrite: true 在 Windows 上整文件替换目标，而不是先删后写。
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // 清理残留失败不应盖过真正的写入异常
                }
            }
        }
    }
}
