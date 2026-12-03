using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VRCFaceTracking.OSC;

namespace VRCFaceTracking.Core.OSC;

public class OscMessage : IDisposable
{
    public OscMessageMeta _meta;
    private IntPtr _metaPtr;
    private GCHandle _blobHandle;
    private bool _disposed;

    public bool IsDisposed => _disposed;

    public string Address
    {
        get => _meta.Address;
        set => _meta.Address = value;
    }

    private readonly Action<object> _valueSetter;

    // 單一純量值（float/int/bool）的快速路徑：型別標記在建構時寫入一次，之後只改寫值欄位的 4 或 1 個位元組。
    private readonly OscValueType _fastType;
    private readonly int _fastOffset = -1;

    /// <summary>
    /// 等同 <c>Value = value</c>，但 float/int/bool 不裝箱、不呼叫 Marshal.StructureToPtr，執行期零配置。
    /// 其他型別沿用原本的路徑。
    /// </summary>
    public void SetValue<T>(T value) where T : struct
    {
        if (_disposed || _meta.Value == IntPtr.Zero)
        {
            return;
        }

        if (_fastOffset >= 0)
        {
            if (typeof(T) == typeof(float) && _fastType == OscValueType.Float)
            {
                Marshal.WriteInt32(_meta.Value, _fastOffset, BitConverter.SingleToInt32Bits(Unsafe.As<T, float>(ref value)));
                return;
            }

            if (typeof(T) == typeof(int) && _fastType == OscValueType.Int)
            {
                Marshal.WriteInt32(_meta.Value, _fastOffset, Unsafe.As<T, int>(ref value));
                return;
            }

            if (typeof(T) == typeof(bool) && _fastType == OscValueType.Bool)
            {
                Marshal.WriteByte(_meta.Value, _fastOffset, Unsafe.As<T, bool>(ref value) ? (byte)1 : (byte)0);
                return;
            }
        }

        _valueSetter?.Invoke(value);
    }

    public object Value
    {
        get
        {
            if (_disposed || _meta.ValueLength == 0 || _meta.Value == IntPtr.Zero)
            {
                return null;
            }
            
            var values = new OscValue[_meta.ValueLength];
            var ptr = _meta.Value;
            for (var i = 0; i < _meta.ValueLength; i++)
            {
                values[i] = Marshal.PtrToStructure<OscValue>(ptr);
                ptr += Marshal.SizeOf<OscValue>();
            }

            return values[0].Value;
        }
        set
        {
            if (_disposed || _meta.Value == IntPtr.Zero)
            {
                return;
            }

            _valueSetter?.Invoke(value);
        }
    }

    public OscMessage(string address, Type type)
    {
        Address = address;
        var oscType = OscUtils.TypeConversions.FirstOrDefault(conv => conv.Key.Item1 == type).Value;
        
        if (oscType != default)
        {
            _meta.ValueLength = 1;
            _meta.Value = Marshal.AllocHGlobal(Marshal.SizeOf<OscValue>() * _meta.ValueLength);
            var oscValue = new OscValue
            {
                Type = oscType.oscType,
            };
            _valueSetter = value =>
            {
                oscValue.Value = value;
                Marshal.StructureToPtr(oscValue, _meta.Value, false);
            };

            // 先把整個結構（含型別標記）寫入一次，之後 SetValue 只需改寫值欄位。
            Marshal.StructureToPtr(oscValue, _meta.Value, false);
            var valueField = oscType.oscType switch
            {
                OscValueType.Float => nameof(OscValue.FloatValue),
                OscValueType.Int => nameof(OscValue.IntValue),
                OscValueType.Bool => nameof(OscValue.BoolValue),
                _ => null,
            };
            if (valueField != null)
            {
                _fastType = oscType.oscType;
                _fastOffset = (int)Marshal.OffsetOf<OscValue>(valueField);
            }
        }
        else    // If we don't have the type, we assume it's a struct and serialize it using reflection
        {
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
            _meta.ValueLength = fields.Length;
            _meta.Value = Marshal.AllocHGlobal(Marshal.SizeOf<OscValue>() * _meta.ValueLength);
            var values = new OscValue[_meta.ValueLength];
            for (var i = 0; i < _meta.ValueLength; i++)
            {
                values[i] = new OscValue
                {
                    Type = OscUtils.TypeConversions.First(conv => conv.Key.Item1 == fields[i].FieldType).Value.oscType,
                };
            }
            _valueSetter = value =>
            {
                for (var j = 0; j < _meta.ValueLength; j++)
                {
                    values[j].Value = fields[j].GetValue(value);
                    Marshal.StructureToPtr(values[j], _meta.Value + Marshal.SizeOf<OscValue>() * j, false);
                }
            };
        }
    }

    // Creates an OscMessage that references a caller-owned buffer. The buffer stays pinned for
    // the lifetime of the message; the caller may rewrite its contents in place between sends.
    public static OscMessage CreateBlob(string address, byte[] buffer, int length)
    {
        var msg = new OscMessage(new OscMessageMeta { Address = address });
        msg._blobHandle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        msg._meta.ValueLength = 1;
        msg._meta.Value = Marshal.AllocHGlobal(Marshal.SizeOf<OscValue>());
        Marshal.StructureToPtr(new OscValue
        {
            Type = OscValueType.Blob,
            Blob = msg._blobHandle.AddrOfPinnedObject(),
            BlobLen = length,
        }, msg._meta.Value, false);
        return msg;
    }

    public static OscMessage TryParseOsc(byte[] bytes, int len, ref int messageIndex)
    {
        var msg = new OscMessage(bytes, len, ref messageIndex);
        if (msg._metaPtr == IntPtr.Zero)
        {
            return null;
        }

        return msg;
    }
    
    public OscMessage(byte[] bytes, int len, ref int messageIndex)
    {
        _metaPtr = fti_osc.parse_osc(bytes, len, ref messageIndex);
        if (_metaPtr != IntPtr.Zero)
        {
            _meta = Marshal.PtrToStructure<OscMessageMeta>(_metaPtr);
        }
    }

    /// <summary>
    /// Encodes stored osc meta into raw bytes using fti_osc lib
    /// </summary>
    /// <param name="buffer">Target byte buffer to serialize to, starting from index 0</param>
    /// <param name="ct">Cancellation Token</param>
    /// <returns>Length of serialized data</returns>
    public async Task<int> Encode(byte[] buffer, CancellationToken ct) => await Task.Run(() => fti_osc.create_osc_message(buffer, ref _meta), ct);

    public OscMessage(OscMessageMeta meta) => _meta = meta;
    
    ~OscMessage()
    {
        ReleaseUnmanagedResources();
    }

    private void ReleaseUnmanagedResources()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_metaPtr != IntPtr.Zero)
        {
            fti_osc.free_osc_message(_metaPtr);
            _metaPtr = IntPtr.Zero;
        }
        else if (_meta.Value != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_meta.Value);
        }

        // Keep native bundle construction from reading a freed Value pointer or null Address.
        _meta.Value = IntPtr.Zero;
        _meta.ValueLength = 0;
        _meta.Address = null;

        if (_blobHandle.IsAllocated)
            _blobHandle.Free();
    }

    public void Dispose()
    {
        ReleaseUnmanagedResources();
        GC.SuppressFinalize(this);
    }
}