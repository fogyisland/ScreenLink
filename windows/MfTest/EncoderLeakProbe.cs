using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenLink.Windows.Core.Interop;
using ScreenLink.Windows.Core.Media;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 定位硬件编码器探测那条路上的泄漏点。
///
/// 已知：走 SoftwareOnly 时反复 Create+Dispose **不漏**（句柄 +0、内存 +0）；
/// 走 HardwareFirst（= 设备上的真实配置，Intel QSV 不可用要回退）时
/// 每创建一次就 +375 句柄 / +36 线程 / +520MB。
///
/// 那这条链上有三个可疑步骤，这里逐个隔离：
///   enum   = 只 MFTEnumEx（枚举硬件 H.264 MFT）+ 释放
///   act    = 枚举 + ActivateObject（激活，也就是把 Intel 那个 MFT 拉起来）+ 只 Release
///   shut   = 枚举 + 激活 + ProcessMessage(MFT_MESSAGE_SHUTDOWN) + Release
/// 如果 act 漏而 shut 不漏 → 根因就是"丢弃 MFT 前没发 SHUTDOWN"。
///
/// 用法: dotnet run -- encprobe [mode] [次数]
/// </summary>
internal static class EncoderLeakProbe
{
    private const int MFT_MESSAGE_COMMAND_FLUSH = 0;
    private const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    private const int MFT_MESSAGE_SET_D3D_MANAGER = 0x20000000;
    private const int MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
    private const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    private const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    private const int MFT_MESSAGE_COMMAND_DRAIN = 0x00000001;
    private const int MFT_MESSAGE_COMMAND_MARKER = 0x20000000;
    private const int MFT_MESSAGE_SHUTDOWN = 0x10000004;

    public static int Run(string mode, int loops)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        H264Encoder.Diagnostic += _ => { };

        var p = Process.GetCurrentProcess();
        void Show(string tag)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            p.Refresh();
            Console.WriteLine($"{tag,-24} handles={p.HandleCount,6} threads={p.Threads.Count,4} " +
                              $"WS={p.WorkingSet64 / 1024 / 1024,6} MB priv={p.PrivateMemorySize64 / 1024 / 1024,6} MB");
        }

        Console.WriteLine($"=== {mode} x{loops} ===");
        Show("start");

        // 先预热一次 MF（第一次枚举要加载 DLL，那部分开销不该算进泄漏）
        Do(mode, 1);
        Show("after warmup");

        for (int i = 0; i < loops; i++) Do(mode, 1);
        Show($"after +{loops}");

        return 0;
    }

    private static void Do(string mode, int times)    {
        for (int i = 0; i < times; i++)
        {
            bool wantShutdown = mode == "shut";            if (mode == "clsid")
            {
                // 对照组：只按 CLSID 建软件编码器（这条不漏）
                try
                {
                    using var enc = H264Encoder.Create(1920, 1072, 30, 6_000_000,
                        H264Encoder.Preference.SoftwareOnly, null);
                }
                catch { }
                continue;
            }

            var activates = new List<IMFActivate>();
            try
            {
                int hr = MFPlatform.MFTEnumEx(
                    MF.MFT_CATEGORY_VIDEO_ENCODER,
                    MF.MFT_ENUM_FLAG_HARDWARE | MF.MFT_ENUM_FLAG_SORTANDFILTER,
                    IntPtr.Zero, IntPtr.Zero, out IntPtr pArray, out int count);
                if (hr != 0 || pArray == IntPtr.Zero || count <= 0) continue;

                for (int k = 0; k < count; k++)
                {
                    IntPtr pp = Marshal.ReadIntPtr(pArray, k * IntPtr.Size);
                    if (pp == IntPtr.Zero) continue;
                    var act = Marshal.GetObjectForIUnknown(pp) as IMFActivate;
                    Marshal.Release(pp);
                    if (act is not null) activates.Add(act);
                }
                Marshal.FreeCoTaskMem(pArray);

                if (mode == "enum") continue;

                foreach (var act in activates)
                {
                    IntPtr pTransform = IntPtr.Zero;
                    IMFTransform? transform = null;
                    try
                    {
                        object? o = null;
                        int ahr = act.ActivateObject(MF.IID_IMFTransform, out pTransform);
                        if (ahr != 0 || pTransform == IntPtr.Zero) continue;
                        o = Marshal.GetObjectForIUnknown(pTransform);
                        transform = o as IMFTransform;
                        if (wantShutdown && transform is not null)
                        {
                            // ⚠️ 关键：硬件 MFT（Intel QSV）内部会起工作线程 + D3D 设备。
                            //    只 Release 不 SHUTDOWN 的话，那些线程和设备会留在
                            //    mfx / igd 的全局状态里，永远不回收。
                            transform.ProcessMessage(MFT_MESSAGE_SHUTDOWN, 0);
                        }

                        // shutobj：走 IMFActivate::ShutdownObject —— 这是激活器自己的
                        // 拆除接口，专门用来放掉 ActivateObject 建出来的东西
                        // （硬件 MFT 的 D3D 设备就在这里面）。
                        if (mode == "shutobj")
                        {
                            try { act.ShutdownObject(); } catch { }
                        }
                        if (mode == "both")
                        {
                            try { transform?.ProcessMessage(MFT_MESSAGE_SHUTDOWN, 0); } catch { }
                            try { act.ShutdownObject(); } catch { }
                        }

                        // cfg / enc：真的把媒体类型设上去 —— 这一步才会让 QSV 初始化
                        // 真正的编码会话（D3D11 设备 + 工作线程）。
                        if (mode is "cfg" or "enc" or "cfgfail" or "cfgfailshut" && transform is not null)
                        {
                            int r = SetupTypes(transform, 1920, 1072, 30, 6_000_000);
                            if (r == 0 && mode == "enc")
                            {
                                var frame = new byte[1920 * 1072 * 3 / 2];
                                Array.Fill(frame, (byte)128);
                                for (int f = 0; f < 5; f++)
                                {
                                    frame[0] = (byte)f;
                                    try { EncodeOnce(transform, frame); } catch { }
                                }
                            }
                            if (r != 0) { /* 这条硬件 MFT 用不了，和现场一样 */ }
                        }

                        // cfgfailshut：配置失败后**先 SHUTDOWN + 抽空事件队列**再释放
                        // （异步 MFT 的工作队列/事件不抽空就会一直留着 → 线程和句柄泄漏）
                        if (mode == "cfgfailshut" && transform is not null)
                        {
                            try { transform.ProcessMessage(MFT_MESSAGE_SHUTDOWN, 0); } catch { }
                            DrainEvents(transform);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("  激活失败: " + ex.Message);
                    }
                    finally
                    {
                        if (pTransform != IntPtr.Zero) Marshal.Release(pTransform);
                        if (transform is not null && Marshal.IsComObject(transform))
                        {
                            try { Marshal.FinalReleaseComObject(transform); } catch { }
                        }
                    }
                }
            }
            finally
            {
                foreach (var a in activates)
                {
                    if (Marshal.IsComObject(a))
                    {
                        try { Marshal.FinalReleaseComObject(a); } catch { }
                    }
                }
            }
        }
    }

    /// <summary>抽空 MFT 的事件队列（异步 MFT 不抽空，工作线程会一直留着）。</summary>
    private static void DrainEvents(IMFTransform t)
    {
        try
        {
            if (t is not IMFMediaEventGenerator gen) return;
            for (int i = 0; i < 64; i++)
            {
                if (gen.GetEvent(0, out IntPtr pEvent) != 0 || pEvent == IntPtr.Zero) break;
                Marshal.Release(pEvent);
            }
        }
        catch { }
    }

    /// <summary>按 NV12 → H.264 协商媒体类型（和 H264Encoder.TrySelectTypes 同构）。</summary>
    private static int SetupTypes(IMFTransform t, int w, int h, int fps, int bitrate)
    {
        IMFMediaType? inType = null, outType = null;
        try
        {
            if (MFPlatform.MFCreateMediaType(out inType) != 0) return -1;
            inType.SetGUID(MF.MF_MT_MAJOR_TYPE, MF.MFMediaType_Video);
            inType.SetGUID(MF.MF_MT_SUBTYPE, MF.MFVideoFormat_NV12);
            inType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)w << 32) | (uint)h);
            inType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1u);
            inType.SetUINT32(MF.MF_MT_INTERLACE_MODE, MF.MFVideoInterlaceMode_Progressive);

            // 先设输入类型（硬件 MFT 必须先设它才允许枚举输出类型）
            IntPtr pIn = Marshal.GetComInterfaceForObject(inType, typeof(IMFMediaType));
            int rIn = t.SetInputType(0, pIn, 0);
            if (rIn != 0) return rIn;

            // 找 H.264 输出类型
            for (int i = 0; ; i++)
            {
                if (t.GetOutputAvailableType(0, i, out IntPtr pType) != 0 || pType == IntPtr.Zero) return -1;
                var cand = Marshal.GetObjectForIUnknown(pType) as IMFMediaType;
                Marshal.Release(pType);
                if (cand is null) continue;
                if (cand.GetGUID(MF.MF_MT_SUBTYPE, out Guid sub) != 0) continue;
                if (sub == MF.MFVideoFormat_H264) { outType = cand; break; }
            }
            if (outType is null) return -1;

            outType.SetUINT64(MF.MF_MT_FRAME_SIZE, ((ulong)(uint)w << 32) | (uint)h);
            outType.SetUINT64(MF.MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1u);
            outType.SetUINT32(MF.MF_MT_AVG_BITRATE, (uint)bitrate);

            IntPtr pOut = Marshal.GetComInterfaceForObject(outType, typeof(IMFMediaType));
            return t.SetOutputType(0, pOut, 0);
        }
        finally
        {
            if (inType is not null && Marshal.IsComObject(inType))
                try { Marshal.FinalReleaseComObject(inType); } catch { }
            if (outType is not null && Marshal.IsComObject(outType))
                try { Marshal.FinalReleaseComObject(outType); } catch { }
        }
    }

    /// <summary>编一帧（NV12 输入，忽略输出）。</summary>
    private static void EncodeOnce(IMFTransform t, byte[] frame)
    {
        if (MFPlatform.MFCreateSample(out var sample) != 0) return;
        try
        {
            if (MFPlatform.MFCreateMemoryBuffer(frame.Length, out var buf) != 0) return;
            try
            {
                if (buf.Lock(out IntPtr dst, out _, out _) != 0) return;
                try { Marshal.Copy(frame, 0, dst, frame.Length); }
                finally { buf.Unlock(); }
                buf.SetCurrentLength((uint)frame.Length);

                IntPtr pBuf = Marshal.GetComInterfaceForObject(buf, typeof(IMFMediaBuffer));
                try { sample.AddBuffer(pBuf); }
                finally { Marshal.Release(pBuf); }
            }
            finally
            {
                if (Marshal.IsComObject(buf)) try { Marshal.FinalReleaseComObject(buf); } catch { }
            }

            IntPtr pSample = Marshal.GetComInterfaceForObject(sample, typeof(IMFSample));
            try { t.ProcessInput(0, pSample, 0); }
            finally { Marshal.Release(pSample); }

            // 取输出（有个陪跑的输出 sample 才收得到）
            IntPtr pData = Marshal.AllocHGlobal(Marshal.SizeOf<MFT_OUTPUT_DATA_BUFFER>());
            try
            {
                var odb = new MFT_OUTPUT_DATA_BUFFER
                {
                    dwStreamID = 0,
                    pSample = IntPtr.Zero,   // → MF 自己给 sample（这条路径实测可行）
                    dwStatus = 0,
                    pEvents = IntPtr.Zero,
                };
                Marshal.StructureToPtr(odb, pData, false);
                t.ProcessOutput(0, 1, pData, out _);
                odb = Marshal.PtrToStructure<MFT_OUTPUT_DATA_BUFFER>(pData);
                if (odb.pSample != IntPtr.Zero) Marshal.Release(odb.pSample);
                if (odb.pEvents != IntPtr.Zero) Marshal.Release(odb.pEvents);
            }
            finally { Marshal.FreeHGlobal(pData); }
        }
        finally
        {
            if (Marshal.IsComObject(sample)) try { Marshal.FinalReleaseComObject(sample); } catch { }
        }
    }
}
