using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AirPlay2Win.Core.Logging;
using NAudio.MediaFoundation;

namespace AirPlay2Win.Core.Audio;

/// <summary>
/// Décodeur audio basé sur les MFT Media Foundation fournis avec Windows
/// (MSAlacDecoder.dll pour l'ALAC, MSAudDecMFT.dll pour l'AAC). Sortie : float 32 bits entrelacé (converti si le MFT ne produit que du PCM entier).
/// Non thread-safe : un décodeur par flux, utilisé depuis un seul thread.
/// </summary>
public sealed class MfAudioDecoder : IDisposable
{
    public static readonly Guid SubtypeAlac = new("63616C61-0000-0010-8000-00AA00389B71"); // FOURCC 'alac'
    public static readonly Guid SubtypeAac = AudioSubtypes.MFAudioFormat_AAC;

    private static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    private static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-9538-4d61-acda-ea29c8c14456");
    private static readonly Guid MFT_CATEGORY_AUDIO_DECODER = MediaFoundationTransformCategories.AudioDecoder;
    private static readonly Guid IID_IMFTransform = typeof(IMFTransform).GUID;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    private static readonly object StartupLock = new();
    private static bool _started;

    private readonly IMFTransform _mft;
    private readonly bool _mftProvidesSamples;
    private readonly int _outputBufferSize;
    private int _outputBits; // 32 = float ; 16/24/32 entiers sinon (_outputIsFloat)
    private bool _outputIsFloat;
    private long _time;

    public int SampleRate { get; }
    public int Channels { get; }
    public string Description { get; }

    private MfAudioDecoder(IMFTransform mft, int sampleRate, int channels, string description)
    {
        _mft = mft;
        (_outputIsFloat, _outputBits) = ReadOutputFormat(mft);
        SampleRate = sampleRate;
        Channels = channels;
        Description = description;
        _mft.GetOutputStreamInfo(0, out var info);
        _mftProvidesSamples = (info.dwFlags & _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        _outputBufferSize = Math.Max(info.cbSize, 64 * 1024);
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
    }

    /// <summary>« Magic cookie » ALAC (ALACSpecificConfig, 24 octets big-endian).</summary>
    public static byte[] AlacConfig(int frameLength = 352, int bitDepth = 16, int channels = 2, int sampleRate = 44100)
    {
        var c = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(c, (uint)frameLength);
        c[4] = 0;          // compatibleVersion
        c[5] = (byte)bitDepth;
        c[6] = 40;         // pb
        c[7] = 10;         // mb
        c[8] = 14;         // kb
        c[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(10), 255); // maxRun
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(12), 0);   // maxFrameBytes
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(16), 0);   // avgBitRate
        BinaryPrimitives.WriteUInt32BigEndian(c.AsSpan(20), (uint)sampleRate);
        return c;
    }

    /// <summary>AudioSpecificConfig AAC-LC (2 octets) pour une fréquence et un nombre de canaux.</summary>
    public static byte[] AacLcConfig(int sampleRate, int channels)
    {
        int[] rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        var idx = Array.IndexOf(rates, sampleRate);
        if (idx < 0) throw new ArgumentException($"Fréquence AAC non supportée : {sampleRate}");
        const int objectType = 2; // AAC-LC
        var v = (objectType << 11) | (idx << 7) | (channels << 3);
        return [(byte)(v >> 8), (byte)v];
    }

    /// <param name="config">ALACSpecificConfig (24 octets) ; l'atome « alac » complet (36 octets) est aussi accepté.</param>
    public static MfAudioDecoder CreateAlac(byte[] config)
    {
        var cfg = config.Length == 36 ? config[12..] : config;
        int sampleRate = (int)BinaryPrimitives.ReadUInt32BigEndian(cfg.AsSpan(20));
        int channels = cfg[9];
        int bitDepth = cfg[5];

        Exception? last = null;
        // Selon la version de Windows, le MFT attend la config seule ou l'atome complet : on essaie les deux.
        foreach (var blob in new[] { cfg, WrapAlacAtom(cfg) })
        {
            try
            {
                var mft = CreateTransform(SubtypeAlac);
                var input = NewAudioType(SubtypeAlac, sampleRate, channels);
                input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, bitDepth);
                input.SetBlob(MediaFoundationAttributes.MF_MT_USER_DATA, blob, blob.Length);
                mft.SetInputType(0, input, 0);
                SetPcmOutput(mft);
                return new MfAudioDecoder(mft, sampleRate, channels, $"ALAC {sampleRate} Hz {bitDepth} bits {channels} canaux (cookie {blob.Length} octets)");
            }
            catch (COMException ex) { last = ex; }
        }
        throw new InvalidOperationException("Le décodeur ALAC de Windows refuse la configuration", last);
    }

    /// <param name="audioSpecificConfig">AudioSpecificConfig MPEG-4 (2 octets pour de l'AAC-LC).</param>
    public static MfAudioDecoder CreateAac(byte[] audioSpecificConfig, int sampleRate, int channels)
    {
        var mft = CreateTransform(SubtypeAac);
        var input = NewAudioType(SubtypeAac, sampleRate, channels);
        input.SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0); // trames AAC brutes
        input.SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);
        input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        // MF_MT_USER_DATA = fin de HEAACWAVEINFO (12 octets) + AudioSpecificConfig
        var userData = new byte[12 + audioSpecificConfig.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(userData, 0);          // wPayloadType = raw
        BinaryPrimitives.WriteUInt16LittleEndian(userData.AsSpan(2), 0x29); // wAudioProfileLevelIndication
        audioSpecificConfig.CopyTo(userData, 12);
        input.SetBlob(MediaFoundationAttributes.MF_MT_USER_DATA, userData, userData.Length);
        mft.SetInputType(0, input, 0);
        SetPcmOutput(mft);
        return new MfAudioDecoder(mft, sampleRate, channels, $"AAC {sampleRate} Hz {channels} canaux");
    }

    /// <summary>
    /// Décode une trame compressée ; renvoie les échantillons float entrelacés produits (parfois aucun).
    /// Une trame vide est ignorée. Après une erreur, le MFT est vidé : sinon il garde la trame fautive et
    /// refuse toutes les suivantes (MF_E_NOTACCEPTING), donc plus aucun son jusqu'au prochain SETUP.
    /// </summary>
    public float[] Decode(ReadOnlySpan<byte> frame, int samplesPerFrame)
    {
        if (frame.IsEmpty) return [];
        try
        {
            return DecodeFrame(frame, samplesPerFrame);
        }
        catch (COMException)
        {
            Flush();
            throw;
        }
    }

    private float[] DecodeFrame(ReadOnlySpan<byte> frame, int samplesPerFrame)
    {
        var sample = MediaFoundationApi.CreateSample();
        var buffer = MediaFoundationApi.CreateMemoryBuffer(frame.Length);
        buffer.Lock(out var ptr, out _, out _);
        Marshal.Copy(frame.ToArray(), 0, ptr, frame.Length);
        buffer.Unlock();
        buffer.SetCurrentLength(frame.Length);
        sample.AddBuffer(buffer);
        var duration = 10_000_000L * samplesPerFrame / SampleRate;
        sample.SetSampleTime(_time);
        sample.SetSampleDuration(duration);
        _time += duration;

        try
        {
            _mft.ProcessInput(0, sample, 0);
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
            Marshal.ReleaseComObject(sample);
        }
        return DrainOutput();
    }

    private float[] DrainOutput()
    {
        var output = new List<float>();
        while (true)
        {
            IMFSample? outSample = null;
            IMFMediaBuffer? outBuffer = null;
            if (!_mftProvidesSamples)
            {
                outSample = MediaFoundationApi.CreateSample();
                outBuffer = MediaFoundationApi.CreateMemoryBuffer(_outputBufferSize);
                outSample.AddBuffer(outBuffer);
            }
            var data = new[] { new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = outSample! } };
            var hr = _mft.ProcessOutput(0, 1, data, out _);
            try
            {
                if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) break;
                if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    SetPcmOutput(_mft);
                    (_outputIsFloat, _outputBits) = ReadOutputFormat(_mft);
                    continue;
                }
                Marshal.ThrowExceptionForHR(hr);

                data[0].pSample.ConvertToContiguousBuffer(out var contiguous);
                contiguous.Lock(out var p, out _, out var len);
                var raw = new byte[len];
                Marshal.Copy(p, raw, 0, len);
                contiguous.Unlock();
                var floats = ToFloat(raw);
                Marshal.ReleaseComObject(contiguous);
                output.AddRange(floats);
            }
            finally
            {
                if (outBuffer is not null) Marshal.ReleaseComObject(outBuffer);
                if (data[0].pSample is not null) Marshal.ReleaseComObject(data[0].pSample);
                if (data[0].pEvents is not null) Marshal.ReleaseComObject(data[0].pEvents);
            }
        }
        return output.ToArray();
    }

    /// <summary>Vide l'état interne (après un saut / FLUSH).</summary>
    public void Flush()
    {
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); } catch { }
        Marshal.ReleaseComObject(_mft);
    }

    // ───────────────────────────── utilitaires ─────────────────────────────

    private static void EnsureStarted()
    {
        lock (StartupLock)
        {
            if (_started) return;
            MediaFoundationApi.Startup();
            _started = true;
        }
    }

    private static IMFTransform CreateTransform(Guid subtype)
    {
        EnsureStarted();
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = MediaTypes.MFMediaType_Audio, guidSubtype = subtype };
        MediaFoundationInterop.MFTEnumEx(MFT_CATEGORY_AUDIO_DECODER,
            _MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | _MFT_ENUM_FLAG.MFT_ENUM_FLAG_LOCALMFT | _MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER,
            input, null!, out var activates, out var count);
        if (count == 0)
            throw new InvalidOperationException($"Aucun décodeur Media Foundation installé pour {subtype}");
        try
        {
            var first = (IMFActivate)Marshal.GetObjectForIUnknown(Marshal.ReadIntPtr(activates));
            first.ActivateObject(IID_IMFTransform, out var obj);
            for (var i = 0; i < count; i++) Marshal.Release(Marshal.ReadIntPtr(activates, i * IntPtr.Size));
            return (IMFTransform)obj;
        }
        finally
        {
            Marshal.FreeCoTaskMem(activates);
        }
    }

    private static IMFMediaType NewAudioType(Guid subtype, int sampleRate, int channels)
    {
        var t = MediaFoundationApi.CreateMediaType();
        t.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Audio);
        t.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, subtype);
        t.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_SAMPLES_PER_SECOND, sampleRate);
        t.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_NUM_CHANNELS, channels);
        return t;
    }

    /// <summary>Choisit une sortie float si possible, sinon PCM entier (le MFT ALAC n'offre que du PCM).</summary>
    private static void SetPcmOutput(IMFTransform mft)
    {
        IMFMediaType? pcm = null;
        for (var i = 0; ; i++)
        {
            IMFMediaType type;
            try { mft.GetOutputAvailableType(0, i, out type); }
            catch (COMException) { break; }
            var mt = new MediaType(type);
            if (mt.SubType == AudioSubtypes.MFAudioFormat_Float)
            {
                mft.SetOutputType(0, type, 0);
                return;
            }
            if (mt.SubType == AudioSubtypes.MFAudioFormat_PCM && pcm is null) pcm = type;
        }
        if (pcm is null) throw new InvalidOperationException("Le décodeur ne propose ni float ni PCM en sortie");
        mft.SetOutputType(0, pcm, 0);
    }

    private static (bool IsFloat, int Bits) ReadOutputFormat(IMFTransform mft)
    {
        mft.GetOutputCurrentType(0, out var type);
        var mt = new MediaType(type);
        return (mt.SubType == AudioSubtypes.MFAudioFormat_Float, mt.BitsPerSample);
    }

    private float[] ToFloat(byte[] raw)
    {
        if (_outputIsFloat)
        {
            var f = new float[raw.Length / 4];
            Buffer.BlockCopy(raw, 0, f, 0, f.Length * 4);
            return f;
        }
        switch (_outputBits)
        {
            case 16:
            {
                var f = new float[raw.Length / 2];
                for (var i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(i * 2)) / 32768f;
                return f;
            }
            case 24:
            {
                var f = new float[raw.Length / 3];
                for (var i = 0; i < f.Length; i++)
                {
                    var v = raw[i * 3] | (raw[i * 3 + 1] << 8) | ((sbyte)raw[i * 3 + 2] << 16);
                    f[i] = v / 8388608f;
                }
                return f;
            }
            case 32:
            {
                var f = new float[raw.Length / 4];
                for (var i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(i * 4)) / 2147483648f;
                return f;
            }
            default:
                throw new NotSupportedException($"PCM {_outputBits} bits non géré");
        }
    }

    private static byte[] WrapAlacAtom(byte[] cfg)
    {
        var atom = new byte[12 + cfg.Length];
        BinaryPrimitives.WriteUInt32BigEndian(atom, (uint)atom.Length);
        "alac"u8.CopyTo(atom.AsSpan(4));
        cfg.CopyTo(atom, 12);
        return atom;
    }

    internal static void LogAvailability()
    {
        try
        {
            using (CreateAlac(AlacConfig())) { }
            Log.Info("audio", "Décodeur ALAC Windows disponible");
        }
        catch (Exception ex) { Log.Error("audio", "Décodeur ALAC indisponible", ex); }
        try
        {
            using (CreateAac(AacLcConfig(44100, 2), 44100, 2)) { }
            Log.Info("audio", "Décodeur AAC Windows disponible");
        }
        catch (Exception ex) { Log.Error("audio", "Décodeur AAC indisponible", ex); }
    }
}
