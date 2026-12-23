using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Globalization;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    // ===== 文件解析与字段选择（配置期，只读） =====

    /// <summary>当前文件解析/复核操作开始前作废旧操作并返回新的取消源与版本号。</summary>
    internal (CancellationTokenSource Cts, int Version) StartFileOperation()
    {
        InvalidateFileOperation(clearBusy: false);
        var cts = new CancellationTokenSource();
        _fileOperationCts = cts;
        return (cts, _fileOperationVersion);
    }

    /// <summary>取消并作废当前文件操作（来源/字段/弹窗变化时调用；旧结果不再回写界面）。</summary>
    internal void InvalidateFileOperation(bool clearBusy = true)
    {
        _fileOperationVersion++;
        var cts = _fileOperationCts;
        _fileOperationCts = null;
        cts?.Cancel();
        if (clearBusy)
        {
            _probing = false;
            _verifying = false;
        }
    }

    /// <summary>用户点击「取消」：只取消不递增版本，让取消结果仍能显示在解析面板上。</summary>
    internal void CancelFileOperation() => _fileOperationCts?.Cancel();

    internal void FinishFileOperation(CancellationTokenSource cts, bool probing)
    {
        if (ReferenceEquals(_fileOperationCts, cts))
        {
            _fileOperationCts = null;
            if (probing)
            {
                _probing = false;
            }
            else
            {
                _verifying = false;
            }
        }

        cts.Dispose();
    }

    /// <summary>
    /// 异步解析数据文件并列出字段清单。全程只读：不移动、不删除、不归档正式生产文件。
    /// </summary>
    /// <remarks>
    /// 读取放在后台线程并带默认 10 秒超时与用户取消：网络共享目录、离线设备或大文件
    /// 不会卡住当前界面，其他配置操作仍可继续。读取中变化会提示文件正在写入。
    /// </remarks>
    internal async Task ProbeFileAsync()
    {
        if (FileProbeBusy)
        {
            return;
        }

        _selectionVerification = null;
        _probing = true;
        _verifying = false;
        var (cts, version) = StartFileOperation();
        FileSchemaProbeResult result;
        try
        {
            result = await FileSchemaProbe.ProbeFileAsync(
                EffectiveDataFilePath,
                EffectiveFileFormat,
                cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new FileSchemaProbeResult(
                false, EffectiveDataFilePath, null, 0, "unknown", false,
                "已取消文件解析", [], [], false)
            {
                FailureKind = FileSchemaProbeFailureKind.Canceled
            };
        }
        catch (Exception ex)
        {
            // 探针内部已兜住 IO/路径/超时异常；这里再兜一层，界面绝不因解析崩掉。
            result = new FileSchemaProbeResult(
                false, EffectiveDataFilePath, null, 0, "unknown", false,
                $"解析失败：{ex.Message}", [], [], false)
            {
                FailureKind = FileSchemaProbeFailureKind.IoError
            };
        }
        finally
        {
            FinishFileOperation(cts, probing: true);
        }

        if (_disposed || version != _fileOperationVersion)
        {
            return;
        }

        _probeResult = result;
        Validate();
    }

    internal void CloseProbe()
    {
        InvalidateFileOperation();
        _probeResult = null;
        _selectionVerification = null;
    }

    /// <summary>
    /// 点「选择」：把字段路径写进地址，并按推断类型落到数值/文本。
    /// </summary>
    /// <remarks>
    /// 数据类型按样例值字面类型落：JSON 数字 → 数值（Double），其余 → 文本（String）。
    /// 像 "00123" 这类条码若是 JSON 字符串会落到文本，避免按数值采集静默丢前导零；
    /// 行内备注会提示"内容是数字，可按数值采集"，需要数值判定时由工程师手动切。
    /// 复核同样异步执行，大文件或网络共享目录不会卡住界面；复核中可点「取消」。
    /// </remarks>
    internal async Task SelectFileFieldAsync(FileFieldInfo field)
    {
        if (!field.Selectable || FileProbeBusy)
        {
            return;
        }

        _tag.Address = field.Path;
        TagIsText = field.Kind != FileFieldKind.Number;
        if (TagIsString && _tag.Length <= 0)
        {
            _tag.Length = 16;
        }

        // 与手动改地址/数据类型同一套副作用：过期旧试读、作废冲突确认、重算忽略项。
        ResetIgnoredConfirmation();
        _warningGenerated = false;
        MarkPreviewStale("已从解析结果选择字段");
        ClearRecommendNote();
        ResetConflictConfirmation();

        _selectionVerification = null;
        _probing = false;
        _verifying = true;
        var (cts, version) = StartFileOperation();
        Validate();

        FileFieldSelectionVerification verification;
        try
        {
            // 选完立即用正式采集解析器复核：配置期选中的路径必须能被采集链路按当前数据类型读到值。
            verification = await FileSchemaProbe.VerifySelectionAsync(
                EffectiveDataFilePath,
                EffectiveFileFormat,
                _tag.Address,
                _tag.DataType,
                Station?.DataFileEventField,
                cts.Token);
        }
        catch (OperationCanceledException)
        {
            verification = new FileFieldSelectionVerification(false, field.Path, "已取消字段复核");
        }
        catch (Exception ex)
        {
            verification = new FileFieldSelectionVerification(
                false,
                field.Path,
                $"正式采集解析器复核异常：{ex.Message}");
        }
        finally
        {
            FinishFileOperation(cts, probing: false);
        }

        if (_disposed || version != _fileOperationVersion)
        {
            return;
        }

        _selectionVerification = verification;
        Validate();
    }

    internal static Severity ProbeErrorSeverity(FileSchemaProbeResult probe)
        => probe.FailureKind switch
        {
            FileSchemaProbeFailureKind.Canceled => Severity.Info,
            FileSchemaProbeFailureKind.FileChanging => Severity.Warning,
            _ => Severity.Error
        };

    /// <summary>解析的文件与当前工站数据文件路径不一致（换过文件却没重新解析）。</summary>
    internal bool ProbePathMismatch
        => _probeResult is { } probe
           && probe.FileExists
           && !string.Equals(
               probe.Path.Trim(), EffectiveDataFilePath.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>当前地址在解析结果里找不到对应字段。</summary>
    internal string? FieldExistenceWarning
    {
        get
        {
            if (_probeResult is not { Ok: true } probe || ProbePathMismatch)
            {
                return null;
            }

            var address = (_tag.Address ?? "").Trim();
            if (address.Length == 0)
            {
                return null;
            }

            return probe.Fields.Any(probeField => string.Equals(probeField.Path, address, StringComparison.Ordinal))
                ? null
                : $"⚠ 字段「{address}」在解析结果中不存在，请检查字段名（JSON 字段区分大小写）或重新解析文件";
        }
    }

    /// <summary>数值类型点位配了非数字样例字段：采集时会报「不是数字」。</summary>
    internal string? FieldTypeWarning
    {
        get
        {
            if (_probeResult is not { Ok: true } probe || ProbePathMismatch || TagIsText)
            {
                return null;
            }

            var probeField = FindProbeField(probe);
            if (probeField is null || probeField.IsEmpty || probeField.IsNumeric)
            {
                return null;
            }

            return $"⚠ 字段「{probeField.Path}」的样例值「{probeField.Sample}」不是数字，而数据类型是数值：采集时会报「不是数字」，请改字段或把数据类型改成文本";
        }
    }

    /// <summary>样例值为空：无法确认类型，提示留意必填设置。</summary>
    internal string? FieldEmptyWarning
    {
        get
        {
            if (_probeResult is not { Ok: true } probe || ProbePathMismatch)
            {
                return null;
            }

            var probeField = FindProbeField(probe);
            if (probeField is not { IsEmpty: true })
            {
                return null;
            }

            return $"⚠ 字段「{probeField.Path}」的样例值为空，无法确认类型；若该字段可能缺值，请留意「必填」设置";
        }
    }

    internal FileFieldInfo? FindProbeField(FileSchemaProbeResult probe)
    {
        var address = (_tag.Address ?? "").Trim();
        return address.Length == 0
            ? null
            : probe.Fields.FirstOrDefault(probeField =>
                string.Equals(probeField.Path, address, StringComparison.Ordinal));
    }

    internal static string FormatProbeTime(DateTime? time)
        => time is { } value ? value.ToString("yyyy-MM-dd HH:mm:ss") : "未知";

    internal static string FormatProbeSize(long size)
    {
        return size switch
        {
            < 1024 => $"{size} B",
            < 1024 * 1024 => $"{size / 1024.0:0.#} KB",
            _ => $"{size / 1024.0 / 1024.0:0.##} MB"
        };
    }

    internal static string EncodingDisplay(string encoding) => encoding switch
    {
        "utf-8" => "UTF-8",
        "utf-8-bom" => "UTF-8（带 BOM）",
        "utf-16le" => "UTF-16 LE",
        "utf-16be" => "UTF-16 BE",
        _ => "无法识别"
    };
}
