using DataTrace.Security;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Display;

namespace DataTrace.Web.Services;

/// <summary>
/// 脱敏日志格式化器：包装 Serilog MessageTemplateTextFormatter，
/// 确保 AI API Key、MCP Token、密码与连接串绝不落入普通控制台或文件日志。
/// </summary>
public sealed class RedactingLogFormatter : ITextFormatter
{
    private readonly MessageTemplateTextFormatter _inner;

    public RedactingLogFormatter(string outputTemplate)
    {
        _inner = new MessageTemplateTextFormatter(outputTemplate);
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var buffer = new StringWriter();
        _inner.Format(logEvent, buffer);
        output.Write(SecretRedactor.Redact(buffer.ToString()));
    }
}
