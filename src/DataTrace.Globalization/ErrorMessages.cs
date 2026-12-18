namespace DataTrace.Globalization;

/// <summary>
/// 登录、改密、错误页与通用操作失败的统一文案。
/// 错误码到中文说法的映射只保留在这里，页面与端点不再各写一份。
/// </summary>
public static class ErrorMessages
{
    /// <summary>登录失败：用户名或密码不对（错误码 "1"）。</summary>
    public const string LoginBadCredentials = "用户名或密码错误。";

    /// <summary>登录失败：账号被 Identity 临时锁定。</summary>
    public const string LoginLocked = "账号因连续登录失败已被临时锁定，请稍后再试或联系管理员解除。";

    /// <summary>登录失败：提交来源不是本站。</summary>
    public const string LoginCrossSite = "登录请求来源异常，已拒绝。请回到本站登录页重新登录。";

    public static string? LoginError(string? error, string badCredentialsCode, string lockedCode, string crossSiteCode)
        => error switch
        {
            null or "" => null,
            _ when error == lockedCode => LoginLocked,
            _ when error == crossSiteCode => LoginCrossSite,
            _ => LoginBadCredentials
        };

    public const string ChangePasswordMissing = "请把当前密码、新密码与确认密码都填上。";
    public const string ChangePasswordMismatch = "两次输入的新密码不一致。";
    public const string ChangePasswordSame = "新密码不能与当前密码相同。";
    public const string ChangePasswordCurrent = "当前密码不正确。";
    public const string ChangePasswordCrossSite = "改密请求来源异常，已拒绝。请重新提交。";
    public const string ChangePasswordUnexpected = "修改失败，请重试；若反复失败请联系管理员。";

    public static string ChangePasswordPolicy(string helperText) => $"新密码不符合要求：{helperText}。";

    public static string? ChangePasswordError(
        string? code,
        string helperText,
        string crossSiteCode)
        => code switch
        {
            null or "" => null,
            "missing" => ChangePasswordMissing,
            "mismatch" => ChangePasswordMismatch,
            "same" => ChangePasswordSame,
            "current" => ChangePasswordCurrent,
            "policy" => ChangePasswordPolicy(helperText),
            _ when code == crossSiteCode => ChangePasswordCrossSite,
            _ => ChangePasswordUnexpected
        };

    public const string ErrorPageUncertain =
        "系统未能确认当前操作是否完成。请先核对页面或记录结果，再决定是否重试；若问题仍在，请联系维护工程师。";
    public const string ErrorPageReportCode = "回报码";
    public const string ErrorPageReportHint =
        "连同发生时间一起报给维护工程师即可：日志里搜这串码，就是这次错误的完整堆栈。";
    public const string ErrorPageEngineerHint =
        "维护工程师可使用回报码与发生时间，在服务器日志中定位完整错误记录。";
    public const string ErrorPageBackToDashboard = "回到实时看板";
    public const string ErrorPageOpenQuery = "数据查询";

    public const string ExportFailedPrefix = "导出失败";
    public const string AuditWriteFailedPrefix = "审计记录写入失败";
    public const string AuditRecordFailedPrefix = "审计记录失败";
    public const string PrintDialogUnavailable = "浏览器没有打开打印对话框，请用 Ctrl+P 重试";

    public static string ExportFailed(string detail) => $"{ExportFailedPrefix}：{detail}";

    public static string ActionFailed(string what, string detail) => $"{what}失败：{detail}";

    public static string AuditWriteFailed(string detail) => $"{AuditWriteFailedPrefix}：{detail}";

    public static string AuditRecordFailed(string detail) => $"{AuditRecordFailedPrefix}：{detail}";

    public static string AuditWriteFailedAfter(string message, string detail)
        => $"{message}，但{AuditWriteFailedPrefix}：{detail}";

    public static string CompletedButAuditRecordFailed(string detail)
        => $"操作已完成，但{AuditRecordFailedPrefix}：{detail}";

    public static string AuditRecordFailedAfter(string message, string detail)
        => $"{message}，但{AuditRecordFailedPrefix}：{detail}";

    public static string RoleCannotExport(string what)
        => $"当前角色无权导出{what}（需要管理员或工程师）";

    // ---------- 统一用户错误提示 ----------
    // 页面和 Toast 不应直接拼接 ex.Message：数据库、IO、网络异常的原始文本对现场用户没有意义，
    // 还可能泄露路径、SQL、堆栈或英文实现细节。业务层主动抛出的中文规则提示（如"不能禁用当前账号"）
    // 仍原样保留；技术异常统一映射为可执行的中文说明，并给出可在日志中检索的诊断码。

    public const string UnexpectedFailure = "操作未完成，请稍后重试；若问题持续请联系管理员。";

    private static readonly string[] TechnicalMarkers =
    [
        "Exception", "SQLite", "System.", "Microsoft.", " at ", "StackTrace", "InnerException",
        "Object reference", "null reference", "database is locked", "no such table",
        "UNIQUE constraint", "FOREIGN KEY", "Connection refused", "ORA-", "timeout expired",
        "Cannot ", "Unable to ", "SQL logic error", "InvalidOperation"
    ];

    /// <summary>
    /// 把异常转换为可直接展示给现场用户的中文说明，绝不拼接原始异常消息。
    /// 业务校验类中文提示（例如"用户名已存在"）保持原样，方便用户按提示修正。
    /// </summary>
    public static string ToUserMessage(Exception ex, string? fallback = null)
    {
        fallback = string.IsNullOrWhiteSpace(fallback) ? UnexpectedFailure : fallback;
        if (ex is null)
        {
            return fallback;
        }

        if (ex is AggregateException aggregate && aggregate.InnerExceptions.Count == 1)
        {
            return ToUserMessage(aggregate.InnerExceptions[0], fallback);
        }

        var typeName = ex.GetType().FullName ?? ex.GetType().Name;
        if (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "当前账号没有执行该操作的权限，请联系管理员。";
        }

        if (ex is TimeoutException or TaskCanceledException)
        {
            return "操作超时，请检查设备或网络状态后重试。";
        }

        if (ex is OperationCanceledException)
        {
            return "操作已取消。";
        }

        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return "所需文件或目录不存在，请联系管理员检查部署配置。";
        }

        if (ex is IOException)
        {
            return "读写文件失败，请检查磁盘空间或文件占用后重试。";
        }

        if (ex is HttpRequestException or System.Net.Sockets.SocketException or System.Net.WebException)
        {
            return "外部服务连接失败，请检查网络或服务地址后重试。";
        }

        if (ex is System.Text.Json.JsonException or FormatException or OverflowException or InvalidCastException)
        {
            return "返回的数据格式异常，请刷新后重试；若问题持续请联系管理员。";
        }

        if (typeName.Contains("SqliteException", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DbUpdate", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DbException", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase))
        {
            return "数据保存或读取失败，请刷新后重试；若问题持续请联系管理员。";
        }

        if (ex is NullReferenceException or IndexOutOfRangeException or KeyNotFoundException
            or ArgumentNullException or ArgumentOutOfRangeException)
        {
            return "系统处理数据时遇到异常，请刷新后重试；若问题持续请联系管理员。";
        }

        if (ex is ArgumentException)
        {
            return IsSafeBusinessMessage(ex.Message)
                ? ex.Message.Trim()
                : "请求参数不正确，请检查输入后重试。";
        }

        if (ex is InvalidOperationException)
        {
            return IsSafeBusinessMessage(ex.Message)
                ? ex.Message.Trim()
                : "当前状态不允许执行该操作，请刷新页面后重试。";
        }

        if (IsSafeBusinessMessage(ex.Message))
        {
            return ex.Message.Trim();
        }

        return fallback;
    }

    /// <summary>可在服务器日志中检索的诊断码，不包含异常原文。</summary>
    public static string DiagnosticCode(Exception ex)
    {
        var typeName = ex.GetType().FullName ?? ex.GetType().Name;
        return ex switch
        {
            UnauthorizedAccessException or System.Security.SecurityException => "DT-AUTH",
            TimeoutException or TaskCanceledException => "DT-TIMEOUT",
            FileNotFoundException or DirectoryNotFoundException or IOException => "DT-IO",
            HttpRequestException or System.Net.Sockets.SocketException or System.Net.WebException => "DT-NET",
            System.Text.Json.JsonException or FormatException or OverflowException or InvalidCastException => "DT-DATA",
            _ when typeName.Contains("SqliteException", StringComparison.OrdinalIgnoreCase)
                   || typeName.Contains("DbUpdate", StringComparison.OrdinalIgnoreCase)
                   || typeName.Contains("DbException", StringComparison.OrdinalIgnoreCase)
                   || typeName.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) => "DT-DB",
            NullReferenceException or IndexOutOfRangeException or KeyNotFoundException => "DT-INTERNAL",
            InvalidOperationException or ArgumentException => "DT-STATE",
            _ => "DT-UNKNOWN"
        };
    }

    /// <summary>折叠诊断区展示内容：只给诊断码与异常类型，不展示可能含路径/SQL 的原始消息。</summary>
    public static string DiagnosticDetail(Exception ex)
        => $"诊断编号：{DiagnosticCode(ex)}（{ex.GetType().Name}，{DateTime.Now:yyyy-MM-dd HH:mm:ss}）";

    private static bool IsSafeBusinessMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        var trimmed = message.Trim();
        if (trimmed.Length > 160 || trimmed.Contains('\n') || trimmed.Contains('\r'))
        {
            return false;
        }

        if (!trimmed.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF))
        {
            return false;
        }

        return !TechnicalMarkers.Any(marker => trimmed.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }
}
