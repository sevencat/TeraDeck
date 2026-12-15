namespace TeraDeck.Core.Logging;

/// <summary>日志级别（从简，风格对齐常见日志框架）。</summary>
public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
    Off = 4,
}

/// <summary>日志从简：一个接口，默认输出到单个本地文件（见 §9）。</summary>
public interface ILog
{
    void Debug(string message);

    void Info(string message);

    void Warn(string message);

    void Error(string message, Exception? exception = null);
}

/// <summary>丢弃全部日志；测试与未配置日志时使用。</summary>
public sealed class NullLog : ILog
{
    public static NullLog Instance { get; } = new();

    private NullLog() { }

    public void Debug(string message) { }

    public void Info(string message) { }

    public void Warn(string message) { }

    public void Error(string message, Exception? exception = null) { }
}
