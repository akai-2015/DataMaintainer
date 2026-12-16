using System.IO;
using System.Text;

namespace DataMaintainer.Services;

/// <summary>日志：界面面板 + 按天滚动的文本文件（logs\yyyyMMdd.log）。</summary>
public sealed class LogService
{
    private readonly object _gate = new();
    private readonly string _dir;

    public LogService(string directory)
    {
        _dir = directory;
        Directory.CreateDirectory(_dir);
    }

    public event Action<string>? LineWritten;

    public void Write(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        Append(line);
        LineWritten?.Invoke(line);
    }

    public void WriteRaw(string message)
    {
        Append("          " + message);
        LineWritten?.Invoke("          " + message);
    }

    private void Append(string line)
    {
        lock (_gate)
        {
            try
            {
                var file = Path.Combine(_dir, $"{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 日志写盘失败不应该影响业务执行
            }
        }
    }
}
