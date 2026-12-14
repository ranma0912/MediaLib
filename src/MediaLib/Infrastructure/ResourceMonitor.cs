using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace MediaLib.Infrastructure;

/// <summary>
/// 采样当前服务进程的资源占用，以及 app_data 所在磁盘的容量。
/// CPU 与磁盘 IO 速率由相邻两次采样差值计算；首次采样只给出累计值，速率为 0。
/// 磁盘 IO 采用进程级计数：Windows 通过 GetProcessIoCounters，Linux 通过 /proc/self/io，
/// 其他平台返回 unavailable 并说明原因，不额外引入第三方依赖。
/// </summary>
public sealed class ResourceMonitor
{
    private readonly object _gate = new();
    private long _lastStamp;
    private TimeSpan _lastCpu;
    private IoSnapshot _lastIo;
    private bool _hasLast;

    public object Sample()
    {
        lock (_gate)
        {
            var stamp = Stopwatch.GetTimestamp();
            using var process = Process.GetCurrentProcess();
            var cpuTotal = SafeCpu(process);
            var io = ReadIo(process);
            var elapsed = _hasLast && stamp > _lastStamp
                ? (stamp - _lastStamp) / (double)Stopwatch.Frequency
                : 0;

            double cpuPercent = 0;
            double readBps = 0, writeBps = 0, readOps = 0, writeOps = 0;
            if (elapsed > 0)
            {
                var cpuDelta = (cpuTotal - _lastCpu).TotalSeconds;
                cpuPercent = Math.Clamp(cpuDelta / elapsed / Math.Max(1, Environment.ProcessorCount) * 100, 0, 100);
                if (io.Available && _lastIo.Available)
                {
                    readBps = Rate(io.ReadBytes, _lastIo.ReadBytes, elapsed);
                    writeBps = Rate(io.WriteBytes, _lastIo.WriteBytes, elapsed);
                    readOps = Rate(io.ReadOps, _lastIo.ReadOps, elapsed);
                    writeOps = Rate(io.WriteOps, _lastIo.WriteOps, elapsed);
                }
            }

            _lastStamp = stamp;
            _lastCpu = cpuTotal;
            _lastIo = io;
            _hasLast = true;

            return new
            {
                available = true,
                sampledAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                intervalSeconds = Math.Round(elapsed, 3),
                hasPreviousSample = elapsed > 0,
                processId = process.Id,
                processorCount = Environment.ProcessorCount,
                memory = ReadMemory(process),
                cpu = new
                {
                    percent = Math.Round(cpuPercent, 2),
                    totalSeconds = Math.Round(cpuTotal.TotalSeconds, 2),
                    threads = SafeThreads(process)
                },
                diskIo = new
                {
                    available = io.Available,
                    reason = io.Reason,
                    readBytesPerSec = Math.Round(readBps, 2),
                    writeBytesPerSec = Math.Round(writeBps, 2),
                    readOpsPerSec = Math.Round(readOps, 2),
                    writeOpsPerSec = Math.Round(writeOps, 2),
                    readBytesTotal = io.ReadBytes,
                    writeBytesTotal = io.WriteBytes,
                    readOpsTotal = io.ReadOps,
                    writeOpsTotal = io.WriteOps
                },
                disk = ReadDisk()
            };
        }
    }

    private static double Rate(ulong current, ulong previous, double seconds)
        => current >= previous ? (current - previous) / seconds : 0;

    private static TimeSpan SafeCpu(Process process)
    {
        try { return process.TotalProcessorTime; }
        catch { return TimeSpan.Zero; }
    }

    private static int SafeThreads(Process process)
    {
        try { return process.Threads.Count; }
        catch { return 0; }
    }

    private static object ReadMemory(Process process)
    {
        long working = 0, privateBytes = 0, virtualBytes = 0;
        try
        {
            working = process.WorkingSet64;
            privateBytes = process.PrivateMemorySize64;
            virtualBytes = process.VirtualMemorySize64;
        }
        catch { /* 某些受限环境可能拒绝读取进程内存信息，保留 0 并由前端显示 — */ }
        return new
        {
            workingSetBytes = working,
            privateBytes,
            virtualBytes,
            managedBytes = GC.GetTotalMemory(false)
        };
    }

    private static IoSnapshot ReadIo(Process process)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (GetProcessIoCounters(process.Handle, out var c))
                    return new IoSnapshot(true, c.ReadTransferCount, c.WriteTransferCount,
                        c.ReadOperationCount, c.WriteOperationCount, null);
                return new IoSnapshot(false, 0, 0, 0, 0,
                    $"GetProcessIoCounters 调用失败，错误码 {Marshal.GetLastWin32Error()}");
            }
            catch (Exception ex)
            {
                return new IoSnapshot(false, 0, 0, 0, 0, ex.Message);
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                ulong readBytes = 0, writeBytes = 0, readOps = 0, writeOps = 0;
                foreach (var line in File.ReadLines("/proc/self/io"))
                {
                    var parts = line.Split(':', 2);
                    if (parts.Length != 2) continue;
                    var key = parts[0].Trim();
                    var raw = parts[1].Trim();
                    if (key == "read_bytes") ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out readBytes);
                    else if (key == "write_bytes") ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out writeBytes);
                    else if (key == "syscr") ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out readOps);
                    else if (key == "syscw") ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out writeOps);
                }
                return new IoSnapshot(true, readBytes, writeBytes, readOps, writeOps, null);
            }
            catch (Exception ex)
            {
                return new IoSnapshot(false, 0, 0, 0, 0, ex.Message);
            }
        }

        return new IoSnapshot(false, 0, 0, 0, 0,
            $"当前系统不支持进程级磁盘 IO 采样：{RuntimeInformation.OSDescription}");
    }

    private static object ReadDisk()
    {
        try
        {
            var root = Path.GetPathRoot(AppPaths.DataDir);
            if (string.IsNullOrWhiteSpace(root)) root = Path.GetPathRoot(Directory.GetCurrentDirectory());
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("无法确定 app_data 所在磁盘");

            var drive = new DriveInfo(root);
            var total = drive.TotalSize;
            var free = drive.AvailableFreeSpace;
            var used = total - free;
            string label;
            try { label = drive.VolumeLabel; }
            catch { label = ""; }
            return new
            {
                available = true,
                path = root,
                label,
                totalBytes = total,
                freeBytes = free,
                usedBytes = used,
                usedPercent = total > 0 ? Math.Round(used * 100d / total, 2) : 0d,
                error = (string)null
            };
        }
        catch (Exception ex)
        {
            return new
            {
                available = false,
                path = (string)null,
                label = "",
                totalBytes = 0L,
                freeBytes = 0L,
                usedBytes = 0L,
                usedPercent = 0d,
                error = ex.Message
            };
        }
    }

    private readonly record struct IoSnapshot(
        bool Available, ulong ReadBytes, ulong WriteBytes, ulong ReadOps, ulong WriteOps, string Reason);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters lpIoCounters);
}
