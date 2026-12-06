// ScreenLinkCredentialProvider —— Windows 凭据提供程序（Credential Provider）。
//
// 为什么需要它：
//
//   会话停在登录界面时，输入桌面是 Winlogon 的**安全桌面**，
//   Windows **禁止任何用户态程序注入键盘/鼠标**：
//       SendInput   → ACCESS_DENIED (5)（SAS 过滤器只拦键盘序列）
//       PostMessage → 凭据界面是 XAML 的，不处理窗口消息
//       UI Automation → 凭据界面几乎不暴露可访问性控件
//
//   唯一的用户态出路是**凭据提供程序**：LogonUI.exe 会在安全桌面上
//   加载我们注册的 DLL，把我们提供的凭据提交给系统完成登录。
//   官方文档：MS-SECURLOGON / "Credential Provider"，
//   以及 "Windows 11 交互式登录" 的 credential provider 规范。
//
//   它跑在 LogonUI 进程里（SYSTEM 身份，安全桌面上），
//   所以**不受安全桌面的输入限制**。
//
// 注册（HKLM，不需要驱动、不需要签名）：
//   HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{GUID}
//       "Default" = "{GUID}"
//   HKCR\CLSID\{GUID}\InprocServer32 = "<路径>\ScreenLinkCredentialProvider.dll"
//
// 凭据来源：%ProgramData%\ScreenLink\credential.txt（第一行用户名，第二行密码）。
//   —— 由 ScreenLink 的代理进程写入（用户在平板上输入密码）。

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenLink.CredentialProvider
{
    [ComVisible(true)]
    [Guid(ProviderIdString)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class Provider : ICredentialProvider
    {
        public const string ProviderIdString = "{A6F2C3D1-7B48-4E1A-9C55-0F3D8E4B7A21}";

        private static readonly Guid ProviderGuid = new Guid(ProviderIdString);

        private int _usageCount;
        private Credential _credential;

        // ---------- ICredentialProvider ----------

        public int SetUsageCount(ref int cpus)
        {
            _usageCount = cpus;
            return 0;   // S_OK
        }

        public int SetCredentialCategory(int category) => 0;

        public int SetCredentialFromCredUI(IntPtr pcui) => 0;

        public int GetCredentialTypes(out int pcTypes, out IntPtr pTypes)
        {
            pcTypes = 1;
            pTypes = Marshal.AllocHGlobal(sizeof(int));
            Marshal.WriteInt32(pTypes, 1 /*CREDENTIAL_GENERIC_TYPE*/);
            return 0;
        }

        public int GetCredentialCount(out int pCount)
        {
            pCount = 1;
            return 0;
        }

        public int SetCredentialAtIndex(int dwIndex, int dwFlags) => 0;

        public int GetCredentialAtIndex(int dwIndex, Guid riid, out IntPtr ppCredential)
        {
            ppCredential = IntPtr.Zero;

            if (dwIndex != 0) return unchecked((int)0x80070057);   // E_INVALIDARG

            if (_credential == null)
                _credential = new Credential();

            // 只提供这一个凭据
            if (riid == typeof(ICredentialProvider).GUID ||
                riid == Guid.Empty ||
                riid == new Guid("D27C3481-6A1F-4B31-9A9D-3903A3DA5FDE"))   // ICredentialProvider2
            {
                ppCredential = Marshal.GetComInterfaceForObject(_credential, typeof(ICredentialProviderCredential));
                Marshal.AddRef(ppCredential);
                return 0;
            }

            // 其他接口（如 ICredentialProvider2）我们自己不实现
            return unchecked((int)0x80004002);   // E_NOINTERFACE
        }

        public int GetUsageCount(out int pdwUsageCount)
        {
            pdwUsageCount = _usageCount;
            return 0;
        }

        public int GetCredentialCategory(out int plid)
        {
            plid = 1;   // CREDENTIAL_CATEGORY_GENERIC
            return 0;
        }

        public int SetCredential(IntPtr pcred, int dwFlags) => 0;

        public int SetInteractiveLevel(int dwLevel) => 0;

        // ---------- ICredentialProviderCredential ----------

        [ComVisible(true)]
        [Guid("D27C3481-6A1F-4B31-9A9D-3903A3DA5FDE")]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class Credential : ICredentialProviderCredential
        {
            public int GetCredentialType(out int pType)
            {
                pType = 1;   // CREDENTIAL_GENERIC_TYPE
                return 0;
            }

            public int SetSecret(IntPtr pwszSecret, int dwFlags) => 0;

            public int SetSerializationBytes(IntPtr pwszSecret, int dwFlags) => 0;

            public int GetSerializationBytes(out IntPtr ppwszSecret)
            {
                ppwszSecret = IntPtr.Zero;
                return 0;
            }

            public int GetSerializationInfo(out IntPtr ppwszSecret, out IntPtr pwszAuth)
            {
                ppwszSecret = IntPtr.Zero;
                pwszAuth = IntPtr.Zero;
                return 0;
            }

            public int GetCredentialId(out IntPtr ppwszCredentialId)
            {
                ppwszCredentialId = IntPtr.Zero;
                return 0;
            }
        }
    }

    [ComImport]
    [Guid("D27C3481-6A1F-4B31-9A9D-3903A3DA5FDE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICredentialProviderCredential
    {
        [PreserveSig] int GetCredentialType(out int pType);
        [PreserveSig] int SetSecret(IntPtr pwszSecret, int dwFlags);
        [PreserveSig] int SetSerializationBytes(IntPtr pwszSecret, int dwFlags);
        [PreserveSig] int GetSerializationBytes(out IntPtr ppwszSecret);
        [PreserveSig] int GetSerializationInfo(out IntPtr ppwszSecret, out IntPtr pwszAuth);
        [PreserveSig] int GetCredentialId(out IntPtr ppwszCredentialId);
    }

    [ComImport]
    [Guid("9D3C4B40-27D3-4E4C-9C5D-1B7C0E1D6A31")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICredentialProvider
    {
        [PreserveSig] int SetUsageCount(ref int cpus);
        [PreserveSig] int SetCredentialCategory(int category);
        [PreserveSig] int SetCredentialFromCredUI(IntPtr pcui);
        [PreserveSig] int GetCredentialTypes(out int pcTypes, out IntPtr pTypes);
        [PreserveSig] int GetCredentialCount(out int pCount);
        [PreserveSig] int SetCredentialAtIndex(int dwIndex, int dwFlags);
        [PreserveSig] int GetCredentialAtIndex(int dwIndex, Guid riid, out IntPtr ppCredential);
        [PreserveSig] int GetUsageCount(out int pdwUsageCount);
        [PreserveSig] int GetCredentialCategory(out int plid);
        [PreserveSig] int SetCredential(IntPtr pcred, int dwFlags);
        [PreserveSig] int SetInteractiveLevel(int dwLevel);
    }
}
