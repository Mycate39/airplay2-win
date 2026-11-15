using System.Runtime.InteropServices;

namespace AirPlay2Win.Core.Mdns;

/// <summary>
/// P/Invoke vers l'API DNS-SD native de Windows (dnsapi.dll, Windows 10 1809+).
/// https://learn.microsoft.com/windows/win32/api/windns/nf-windns-dnsserviceregister
/// </summary>
internal static partial class WindowsDnsSd
{
    public const uint DNS_QUERY_REQUEST_VERSION1 = 1;
    public const uint DNS_REQUEST_PENDING = 9506;
    public const uint ERROR_SUCCESS = 0;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void DnsServiceRegisterComplete(uint status, IntPtr queryContext, IntPtr instance);

    [StructLayout(LayoutKind.Sequential)]
    public struct DNS_SERVICE_REGISTER_REQUEST
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr pServiceInstance;
        public IntPtr pRegisterCompletionCallback;
        public IntPtr pQueryContext;
        public IntPtr hCredentials;
        public int unicastEnabled; // BOOL
    }

    /// <summary>Début de DNS_SERVICE_INSTANCE (seul pszInstanceName est lu par nous).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DNS_SERVICE_INSTANCE_HEAD
    {
        public IntPtr pszInstanceName;
        public IntPtr pszHostName;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr DnsServiceConstructInstance(
        string pServiceName,
        string pHostName,
        IntPtr pIp4, // IP4_ADDRESS* (DWORD, ordre réseau)
        IntPtr pIp6, // IP6_ADDRESS*
        ushort wPort,
        ushort wPriority,
        ushort wWeight,
        uint dwPropertiesCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    public static extern void DnsServiceFreeInstance(IntPtr pInstance);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    public static extern uint DnsServiceRegister(IntPtr pRequest, IntPtr pCancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    public static extern uint DnsServiceDeRegister(IntPtr pRequest, IntPtr pCancel);
}
