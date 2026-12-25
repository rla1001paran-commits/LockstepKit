param(
    [Parameter(Mandatory=$true)][string]$FramesDir,
    [Parameter(Mandatory=$true)][string]$OutMp4,
    [int]$Fps = 20,
    [int]$Bitrate = 3800000
)

# Reusable H.264 MP4 encoder using built-in Windows Media Foundation (0 external dependencies).
# Usage:
#   1) Run LockstepKit.Playtest.exe --record-battle <FramesDir>
#   2) Run scripts\encode_highlights_mp4.ps1 -FramesDir <FramesDir> -OutMp4 <OutMp4> -Fps 20
$code = @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

public static class MfMp4Encoder
{
    static readonly Guid MF_MT_MAJOR_TYPE = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MF_MT_SUBTYPE = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MF_MT_AVG_BITRATE = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    static readonly Guid MF_MT_INTERLACE_MODE = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid MF_MT_FRAME_SIZE = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid MF_MT_FRAME_RATE = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid MFMediaType_Video = new Guid("73646976-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_H264 = new Guid("34363248-0000-0010-8000-00aa00389b71");
    static readonly Guid MFVideoFormat_RGB32 = new Guid("00000016-0000-0010-8000-00aa00389b71");

    [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IMFMediaType ppMFType);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IMFSample ppIMFSample);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)]
    static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, IntPtr pByteStream, IntPtr pAttributes, out IMFSinkWriter ppSinkWriter);

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void _0(); void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7();
        void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14();
        void _15(); void _16(); void _17();
        [PreserveSig] int SetUINT32(ref Guid guidKey, int unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        void _20();
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType { }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void _a00(); void _a01(); void _a02(); void _a03(); void _a04(); void _a05(); void _a06(); void _a07(); void _a08(); void _a09();
        void _a10(); void _a11(); void _a12(); void _a13(); void _a14(); void _a15(); void _a16(); void _a17(); void _a18(); void _a19();
        void _a20(); void _a21(); void _a22(); void _a23(); void _a24(); void _a25(); void _a26(); void _a27(); void _a28(); void _a29();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime();
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        void GetSampleDuration();
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        void GetBufferCount(); void GetBufferByIndex(); void ConvertToContiguousBuffer();
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out int pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(int dwStreamIndex, IMFMediaType pInputMediaType, IntPtr pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(int dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(int dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int dwMarkerType, int dwStreamIndex, IntPtr pvContext);
        [PreserveSig] int NotifyEndOfSegment(int dwStreamIndex);
        [PreserveSig] int Flush(int dwStreamIndex);
        [PreserveSig] int FinalizeWriting();
    }

    static void Check(int hr, string where) { if (hr < 0) throw new Exception(where + " failed: 0x" + hr.ToString("X8")); }
    static ulong Pack(int hi, int lo) { return ((ulong)(uint)hi << 32) | (uint)lo; }

    public static string Encode(string inDir, string outMp4, int fps, int bitrate)
    {
        var files = Directory.GetFiles(inDir, "*.*")
            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal).ToArray();
        if (files.Length == 0) throw new Exception("No image files");

        int w, h;
        using (var first = new Bitmap(files[0])) { w = first.Width & ~1; h = first.Height & ~1; }
        int stride = w * 4;
        long frameDur = 10000000L / fps;
        if (File.Exists(outMp4)) File.Delete(outMp4);

        Check(MFStartup(0x00020070, 0), "MFStartup");
        try
        {
            IMFSinkWriter writer;
            Check(MFCreateSinkWriterFromURL(outMp4, IntPtr.Zero, IntPtr.Zero, out writer), "CreateSinkWriter");
            IMFMediaType outType; Check(MFCreateMediaType(out outType), "CreateOutType");
            var outAttr = (IMFAttributes)outType;
            Guid maj = MFMediaType_Video, subOut = MFVideoFormat_H264;
            Guid kMaj = MF_MT_MAJOR_TYPE, kSub = MF_MT_SUBTYPE, kBr = MF_MT_AVG_BITRATE, kInt = MF_MT_INTERLACE_MODE;
            Guid kSz = MF_MT_FRAME_SIZE, kFr = MF_MT_FRAME_RATE, kPar = MF_MT_PIXEL_ASPECT_RATIO;
            Check(outAttr.SetGUID(ref kMaj, ref maj), "out.maj");
            Check(outAttr.SetGUID(ref kSub, ref subOut), "out.sub");
            Check(outAttr.SetUINT32(ref kBr, bitrate), "out.br");
            Check(outAttr.SetUINT32(ref kInt, 2), "out.interlace");
            Check(outAttr.SetUINT64(ref kSz, Pack(w, h)), "out.size");
            Check(outAttr.SetUINT64(ref kFr, Pack(fps, 1)), "out.fps");
            Check(outAttr.SetUINT64(ref kPar, Pack(1, 1)), "out.par");
            int streamIdx; Check(writer.AddStream(outType, out streamIdx), "AddStream");

            IMFMediaType inType; Check(MFCreateMediaType(out inType), "CreateInType");
            var inAttr = (IMFAttributes)inType;
            Guid subIn = MFVideoFormat_RGB32;
            Check(inAttr.SetGUID(ref kMaj, ref maj), "in.maj");
            Check(inAttr.SetGUID(ref kSub, ref subIn), "in.sub");
            Check(inAttr.SetUINT32(ref kInt, 2), "in.interlace");
            Check(inAttr.SetUINT64(ref kSz, Pack(w, h)), "in.size");
            Check(inAttr.SetUINT64(ref kFr, Pack(fps, 1)), "in.fps");
            Check(inAttr.SetUINT64(ref kPar, Pack(1, 1)), "in.par");
            Check(writer.SetInputMediaType(streamIdx, inType, IntPtr.Zero), "SetInputMediaType");
            Check(writer.BeginWriting(), "BeginWriting");

            byte[] rowBuf = new byte[stride];
            for (int i = 0; i < files.Length; i++)
            {
                using (var src = new Bitmap(files[i]))
                {
                    var bd = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        IMFMediaBuffer buf; Check(MFCreateMemoryBuffer(stride * h, out buf), "CreateBuf");
                        IntPtr dst; int maxLen, curLen; Check(buf.Lock(out dst, out maxLen, out curLen), "BufLock");
                        for (int y = 0; y < h; y++)
                        {
                            Marshal.Copy(IntPtr.Add(bd.Scan0, (h - 1 - y) * bd.Stride), rowBuf, 0, stride);
                            Marshal.Copy(rowBuf, 0, IntPtr.Add(dst, y * stride), stride);
                        }
                        Check(buf.Unlock(), "BufUnlock");
                        Check(buf.SetCurrentLength(stride * h), "SetLen");

                        IMFSample sample; Check(MFCreateSample(out sample), "CreateSample");
                        Check(sample.AddBuffer(buf), "AddBuffer");
                        Check(sample.SetSampleTime(i * frameDur), "SetTime");
                        Check(sample.SetSampleDuration(frameDur), "SetDur");
                        Check(writer.WriteSample(streamIdx, sample), "WriteSample");
                        Marshal.ReleaseComObject(sample);
                        Marshal.ReleaseComObject(buf);
                    }
                    finally { src.UnlockBits(bd); }
                }
            }

            Check(writer.FinalizeWriting(), "Finalize");
            double kb = new FileInfo(outMp4).Length / 1024.0;
            return string.Format("OK: {0} frames ({1}x{2}@{3}fps) -> {4} ({5:F1} KB)", files.Length, w, h, fps, outMp4, kb);
        }
        finally { MFShutdown(); }
    }
}
'@
Add-Type -TypeDefinition $code -ReferencedAssemblies System.Drawing.dll
[MfMp4Encoder]::Encode($FramesDir, $OutMp4, $Fps, $Bitrate)
