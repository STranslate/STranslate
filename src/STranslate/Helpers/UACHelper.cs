using STranslate.Core;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace STranslate.Helpers;

internal class UACHelper
{
    /// <summary>
    /// 使用 Host 进程按指定模式拉起程序，可选等待旧进程退出后再启动。
    /// </summary>
    /// <param name="mode">启动模式。</param>
    /// <param name="delay">启动延时（秒）。</param>
    /// <param name="waitPid">等待退出的旧进程 PID。</param>
    /// <param name="waitTimeoutSec">等待旧进程退出超时时间（秒）。</param>
    public static void Run(StartMode mode, int delay = 0, int? waitPid = null, int waitTimeoutSec = 6)
    {
        var modeStr = mode switch
        {
            StartMode.Normal => "direct",
            StartMode.Admin => "elevated",
            StartMode.SkipUACAdmin => "task",
            _ => throw new InvalidOperationException("Unsupported start mode for admin")
        };
        var target = mode switch
        {
            StartMode.Normal => DataLocation.AppExePath,
            StartMode.Admin => DataLocation.AppExePath,
            StartMode.SkipUACAdmin => Constant.TaskName,
            _ => throw new InvalidOperationException("Unsupported start mode for admin")
        };

        string[] args = ["start", "-m", modeStr, "-t", target];
        if (delay > 0)
        {
            args = [.. args, "-d", delay.ToString()];
        }

        if (waitPid is > 0)
        {
            var normalizedTimeoutSec = waitTimeoutSec > 0 ? waitTimeoutSec : 1;
            args = [.. args, "--wait-pid", waitPid.Value.ToString(), "--wait-timeout", normalizedTimeoutSec.ToString()];
        }

        Utilities.ExecuteProgram(DataLocation.HostExePath, args);
    }

    public static void Create()
    {
        var info = GetTaskInfo(Constant.TaskName);
        if (!info.Success || ShouldRecreateTask(info.Output, DataLocation.AppExePath))
        {
            string[] args = ["task", "-a", "create", "-n", Constant.TaskName, "-p", DataLocation.AppExePath, "-f"];
            var isNeedAdmin = !IsUserAdministrator();
            Utilities.ExecuteProgram(DataLocation.HostExePath, args, isNeedAdmin, true);
        }
    }

    internal static bool ShouldRecreateTask(string taskXml, string executablePath)
    {
        try
        {
            var task = XElement.Parse(taskXml);
            var ns = task.Name.Namespace;
            var command = task.Element(ns + "Actions")?.Element(ns + "Exec")?.Element(ns + "Command");
            if (!string.Equals(command?.Value.Trim().Trim('"'), executablePath, StringComparison.OrdinalIgnoreCase))
                return true;

            // schtasks 导出时会省略默认的 72 小时时限，只迁移旧默认值，保留用户设置的其他时长。
            var limit = task.Element(ns + "Settings")?.Element(ns + "ExecutionTimeLimit");
            return limit is null || XmlConvert.ToTimeSpan(limit.Value) == TimeSpan.FromHours(72);
        }
        catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
        {
            Debug.WriteLine($"无法解析跳过 UAC 的计划任务，保留已有配置。{ex.Message}");
            return false;
        }
    }

    public static void Delete()
    {
        string[] args = ["task", "-a", "delete", "-n", Constant.TaskName];
        var isNeedAdmin = !IsUserAdministrator();
        Utilities.ExecuteProgram(DataLocation.HostExePath, args, isNeedAdmin);
    }

    public static bool Exist()
    {
        return TaskExists(Constant.TaskName).Success;
    }

    #region TaskScheduler

    private const string DefaultAuthorPrefix = "STranslate";
    private const string DefaultUserSid = "S-1-5-21-0-0-0-1001";

    /// <summary>
    /// 创建任务计划（无触发器，手动执行）
    /// </summary>

    public static TaskOperationResult CreateTask(string exePath, string taskName, string? author = null)
    {
        var config = new TaskConfiguration
        {
            ExecutablePath = exePath,
            TaskName = taskName,
            Author = author
        };
        return CreateTask(config);
    }

    /// <summary>
    /// 创建任务计划（使用配置对象）
    /// </summary>
    public static TaskOperationResult CreateTask(TaskConfiguration config)
    {
        try
        {
            // 参数验证
            var validationResult = ValidateTaskConfiguration(config);
            if (!validationResult.Success)
                return validationResult;

            // 检查管理员权限
            if (!IsRunAsAdministrator())
                return TaskOperationResult.CreateFailure("需要管理员权限才能创建任务计划");

            // 检查文件是否存在
            if (!File.Exists(config.ExecutablePath))
                return TaskOperationResult.CreateFailure($"找不到可执行文件: {config.ExecutablePath}");

            // 设置默认值
            config.WorkingDirectory ??= Path.GetDirectoryName(config.ExecutablePath);
            config.Author ??= $"{DefaultAuthorPrefix} - {Environment.UserName.ToLower()}";

            // 删除现有任务
            var existsResult = TaskExists(config.TaskName);
            if (existsResult.Success)
            {
                var deleteResult = DeleteTask(config.TaskName);
                if (!deleteResult.Success)
                    return TaskOperationResult.CreateFailure($"无法删除现有任务: {deleteResult.Message}");
            }

            // 创建XML配置并执行
            return CreateTaskFromConfiguration(config);
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("创建任务时发生异常", ex.Message, ex);
        }
    }

    /// <summary>
    /// 删除任务计划
    /// </summary>
    public static TaskOperationResult DeleteTask(string taskName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(taskName))
                return TaskOperationResult.CreateFailure("任务名称不能为空");

            if (!IsRunAsAdministrator())
                return TaskOperationResult.CreateFailure("需要管理员权限才能删除任务计划");

            return ExecuteSchTasksCommand($"/Delete /TN \"{taskName}\" /F", "删除任务");
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("删除任务时发生异常", ex.Message, ex);
        }
    }

    /// <summary>
    /// 检查任务是否存在
    /// </summary>
    public static TaskOperationResult TaskExists(string taskName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(taskName))
                return TaskOperationResult.CreateFailure("任务名称不能为空");

            var result = ExecuteSchTasksCommand($"/Query /TN \"{taskName}\"", "查询任务");
            result.Message = result.Success ? "任务存在" : "任务不存在";
            return result;
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("查询任务时发生异常", ex.Message, ex);
        }
    }

    /// <summary>
    /// 运行指定的任务计划
    /// </summary>
    public static TaskOperationResult RunTask(string taskName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(taskName))
                return TaskOperationResult.CreateFailure("任务名称不能为空");

            return ExecuteSchTasksCommand($"/Run /TN \"{taskName}\"", "运行任务");
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("运行任务时发生异常", ex.Message, ex);
        }
    }

    /// <summary>
    /// 获取任务的 XML 定义
    /// </summary>
    public static TaskOperationResult GetTaskInfo(string taskName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(taskName))
                return TaskOperationResult.CreateFailure("任务名称不能为空");

            return ExecuteSchTasksCommand($"/Query /TN \"{taskName}\" /XML", "获取任务信息");
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("获取任务信息时发生异常", ex.Message, ex);
        }
    }

    /// <summary>
    /// 列出所有任务（可选择性过滤）
    /// </summary>
    public static TaskOperationResult ListTasks(string? filter = null)
    {
        try
        {
            string args = "/Query /FO LIST";
            if (!string.IsNullOrWhiteSpace(filter))
                args += $" /TN \"{filter}\"";

            return ExecuteSchTasksCommand(args, "列出任务");
        }
        catch (Exception ex)
        {
            return TaskOperationResult.CreateFailure("列出任务时发生异常", ex.Message, ex);
        }
    }

    #region 私有方法

    private static TaskOperationResult ValidateTaskConfiguration(TaskConfiguration config)
    {
        if (config == null)
            return TaskOperationResult.CreateFailure("配置对象不能为空");

        if (string.IsNullOrWhiteSpace(config.ExecutablePath))
            return TaskOperationResult.CreateFailure("可执行文件路径不能为空");

        if (string.IsNullOrWhiteSpace(config.TaskName))
            return TaskOperationResult.CreateFailure("任务名称不能为空");

        if (config.TaskName.Contains('"') || config.TaskName.Contains('\\'))
            return TaskOperationResult.CreateFailure("任务名称包含非法字符");

        return TaskOperationResult.CreateSuccess("配置验证通过");
    }

    private static bool IsRunAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static string GetCurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.ToString() ?? DefaultUserSid;
        }
        catch
        {
            return DefaultUserSid;
        }
    }

    private static TaskOperationResult CreateTaskFromConfiguration(TaskConfiguration config)
    {
        string? tempXmlPath = null;
        try
        {
            // 生成XML内容
            string xmlContent = CreateTaskXml(config);
            tempXmlPath = Path.Combine(Path.GetTempPath(), $"Task_{Guid.NewGuid():N}.xml");

            // 写入临时文件 - 使用 Unicode 编码（UTF-16LE）
            File.WriteAllText(tempXmlPath, xmlContent, Encoding.Unicode);

            // 执行创建命令
            return ExecuteSchTasksCommand($"/Create /TN \"{config.TaskName}\" /XML \"{tempXmlPath}\" /F", "创建任务");
        }
        finally
        {
            // 清理临时文件
            if (tempXmlPath != null && File.Exists(tempXmlPath))
            {
                try
                {
                    File.Delete(tempXmlPath);
                }
                catch
                {
                    // 忽略清理失败
                }
            }
        }
    }

    private static TaskOperationResult ExecuteSchTasksCommand(string arguments, string operationName)
    {
        using var process = CreateSchTasksProcess(arguments);

        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        // 异步读取输出，避免死锁
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                outputBuilder.AppendLine(e.Data);
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                errorBuilder.AppendLine(e.Data);
        };

        process.Start();

        // 开始异步读取
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        process.WaitForExit();

        string output = outputBuilder.ToString().Trim();
        string error = errorBuilder.ToString().Trim();
        bool success = process.ExitCode == 0;

        return new TaskOperationResult
        {
            Success = success,
            Message = success ? $"{operationName}成功" : $"{operationName}失败 (ExitCode: {process.ExitCode})",
            Output = output,
            Error = error,
            ExitCode = process.ExitCode
        };
    }

    private static Process CreateSchTasksProcess(string arguments)
    {
        return new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"chcp 65001 > nul && schtasks {arguments}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
    }

    internal static string CreateTaskXml(TaskConfiguration config)
    {
        string userSid = GetCurrentUserSid();
        var limit = config.ExecutionTimeLimit > TimeSpan.Zero ? config.ExecutionTimeLimit : TimeSpan.Zero;

        var xml = new StringBuilder();
        xml.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>");
        xml.AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">");
        xml.AppendLine("  <RegistrationInfo>");
        xml.AppendLine($"    <Author>{SecurityElement.Escape(config.Author!)}</Author>");
        xml.AppendLine($"    <URI>\\{SecurityElement.Escape(config.TaskName)}</URI>");
        xml.AppendLine($"    <Date>{DateTime.Now:yyyy-MM-ddTHH:mm:ss}</Date>");
        xml.AppendLine("  </RegistrationInfo>");
        xml.AppendLine("  <Triggers />");
        xml.AppendLine("  <Principals>");
        xml.AppendLine("    <Principal id=\"Author\">");
        xml.AppendLine($"      <UserId>{userSid}</UserId>");
        xml.AppendLine("      <LogonType>InteractiveToken</LogonType>");
        xml.AppendLine("      <RunLevel>HighestAvailable</RunLevel>");
        xml.AppendLine("    </Principal>");
        xml.AppendLine("  </Principals>");
        xml.AppendLine("  <Settings>");
        xml.AppendLine($"    <DisallowStartIfOnBatteries>{config.DisallowStartIfOnBatteries.ToString().ToLower()}</DisallowStartIfOnBatteries>");
        xml.AppendLine($"    <StopIfGoingOnBatteries>{config.StopIfGoingOnBatteries.ToString().ToLower()}</StopIfGoingOnBatteries>");
        xml.AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>");
        xml.AppendLine("    <StartWhenAvailable>false</StartWhenAvailable>");
        xml.AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>");
        xml.AppendLine("    <IdleSettings>");
        xml.AppendLine("      <StopOnIdleEnd>true</StopOnIdleEnd>");
        xml.AppendLine("      <RestartOnIdle>false</RestartOnIdle>");
        xml.AppendLine("    </IdleSettings>");
        xml.AppendLine($"    <AllowStartOnDemand>{config.AllowStartOnDemand.ToString().ToLower()}</AllowStartOnDemand>");
        xml.AppendLine("    <Enabled>true</Enabled>");
        xml.AppendLine($"    <Hidden>{config.Hidden.ToString().ToLower()}</Hidden>");
        xml.AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>");
        xml.AppendLine("    <WakeToRun>false</WakeToRun>");
        xml.AppendLine($"    <ExecutionTimeLimit>{XmlConvert.ToString(limit)}</ExecutionTimeLimit>");
        xml.AppendLine($"    <Priority>{(int)config.Priority}</Priority>");
        xml.AppendLine("  </Settings>");
        xml.AppendLine("  <Actions Context=\"Author\">");
        xml.AppendLine("    <Exec>");
        xml.AppendLine($"      <Command>{SecurityElement.Escape(config.ExecutablePath)}</Command>");
        xml.AppendLine($"      <WorkingDirectory>{SecurityElement.Escape(config.WorkingDirectory!)}</WorkingDirectory>");
        xml.AppendLine("    </Exec>");
        xml.AppendLine("  </Actions>");
        xml.AppendLine("</Task>");

        return xml.ToString();
    }

    #endregion

    /// <summary>
    /// 操作结果模型
    /// </summary>
    public class TaskOperationResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public string Output { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public int ExitCode { get; set; }
        public Exception? Exception { get; set; }

        public static TaskOperationResult CreateSuccess(string message = "操作成功", string output = "")
            => new() { Success = true, Message = message, Output = output };

        public static TaskOperationResult CreateFailure(string message, string error = "", Exception? ex = null)
            => new() { Success = false, Message = message, Error = error, Exception = ex };
    }

    /// <summary>
    /// 任务计划配置
    /// </summary>
    public class TaskConfiguration
    {
        public string ExecutablePath { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string? Author { get; set; }
        public string? WorkingDirectory { get; set; }
        public TaskPriority Priority { get; set; } = TaskPriority.Normal;
        public TimeSpan ExecutionTimeLimit { get; set; } = TimeSpan.Zero;
        public bool AllowStartOnDemand { get; set; } = true;
        public bool DisallowStartIfOnBatteries { get; set; } = false;
        public bool StopIfGoingOnBatteries { get; set; } = false;
        public bool Hidden { get; set; } = false;
    }

    public enum TaskPriority
    {
        Critical = 0,
        High = 1,
        Normal = 4,
        Low = 7,
        Idle = 10
    }

    #endregion

    #region Administrators

    public static bool IsUserAdministrator()
    {
        var identity = WindowsIdentity.GetCurrent();
        WindowsPrincipal principal = new(identity);

        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    #endregion
}
