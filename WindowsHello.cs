using System.Runtime.InteropServices;

namespace RemoteHub;

/// <summary>
/// Windows Hello 驗證（臉部、指紋或 PIN）：Windows.Security.Credentials.UI.UserConsentVerifier。
/// 直接呼叫 WinRT 的 COM 介面（介面 GUID、方法順序取自 Windows SDK 的 windows.security.credentials.ui.h
/// 與 UserConsentVerifierInterop.h），不必改目標框架或加套件。
/// </summary>
static class WindowsHello
{
    // 可用性（UserConsentVerifierAvailability）：0 可用、1 沒有裝置、2 使用者尚未設定、3 原則停用、4 裝置忙碌
    // 驗證結果（UserConsentVerificationResult）：0 通過、1 沒有裝置、2 尚未設定、3 原則停用、4 忙碌、5 失敗次數過多、6 取消
    public const int Verified = 0, Canceled = 6;

    const string ClassName = "Windows.Security.Credentials.UI.UserConsentVerifier";
    static readonly Guid StaticsIid = new("AF4F3F91-564C-4DDC-B8B5-973447627C65");   // IUserConsentVerifierStatics
    static readonly Guid InteropIid = new("39E050C3-4E74-441A-8DC0-B81104DF949C");   // IUserConsentVerifierInterop
    static readonly Guid ResultOpIid = new("FD596FFD-2318-558F-9DBE-D21DF43764A5");  // IAsyncOperation<UserConsentVerificationResult>
    static readonly Guid AsyncInfoIid = new("00000036-0000-0000-C000-000000000046"); // IAsyncInfo

    /// <summary>檢查這台電腦能不能用 Windows Hello；回傳可用性代碼（0 = 可用）。</summary>
    public static async Task<int> CheckAvailabilityAsync()
    {
        IntPtr statics = GetFactory(StaticsIid);
        IntPtr op;
        try { Check(Method<GetPointer>(statics, 6)(statics, out op)); } // CheckAvailabilityAsync
        finally { Marshal.Release(statics); }
        return await WaitAsync(op);
    }

    /// <summary>跳出 Windows Hello 驗證視窗（屬於 owner 視窗）；回傳驗證結果代碼（0 = 通過）。</summary>
    public static async Task<int> VerifyAsync(IntPtr owner, string message)
    {
        IntPtr interop = GetFactory(InteropIid);
        IntPtr op;
        Check(WindowsCreateString(message, message.Length, out IntPtr hmessage));
        try { Check(Method<RequestForWindow>(interop, 6)(interop, owner, hmessage, ResultOpIid, out op)); }
        finally
        {
            WindowsDeleteString(hmessage);
            Marshal.Release(interop);
        }
        return await WaitAsync(op);
    }

    /// <summary>等非同步作業完成（每 100 毫秒看一次狀態，不卡住畫面），取回列舉結果。</summary>
    static async Task<int> WaitAsync(IntPtr op)
    {
        IntPtr info = IntPtr.Zero;
        try
        {
            Check(Marshal.QueryInterface(op, in AsyncInfoIid, out info));
            while (true)
            {
                Check(Method<GetInt>(info, 7)(info, out int status)); // IAsyncInfo.Status：0 進行中、1 完成、2 取消、3 錯誤
                if (status == 1)
                {
                    Check(Method<GetInt>(op, 8)(op, out int result)); // IAsyncOperation<T>.GetResults
                    return result;
                }
                if (status == 2) return Canceled;
                if (status == 3)
                {
                    Check(Method<GetInt>(info, 8)(info, out int error)); // IAsyncInfo.ErrorCode
                    Marshal.ThrowExceptionForHR(error);
                }
                await Task.Delay(100);
            }
        }
        finally
        {
            if (info != IntPtr.Zero)
            {
                Method<NoArgs>(info, 10)(info); // IAsyncInfo.Close
                Marshal.Release(info);
            }
            Marshal.Release(op);
        }
    }

    static IntPtr GetFactory(Guid iid)
    {
        Check(WindowsCreateString(ClassName, ClassName.Length, out IntPtr hclass));
        try
        {
            Check(RoGetActivationFactory(hclass, in iid, out IntPtr factory));
            return factory;
        }
        finally { WindowsDeleteString(hclass); }
    }

    static T Method<T>(IntPtr obj, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size));

    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetPointer(IntPtr self, out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetInt(IntPtr self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int NoArgs(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int RequestForWindow(IntPtr self, IntPtr appWindow, IntPtr message, in Guid riid, out IntPtr asyncOperation);

    [DllImport("combase.dll")] static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr hstring);
}
