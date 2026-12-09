using System.Security.Cryptography;
using Microsoft.Win32;

namespace PcMaintenance.Remote.Agent.Session;

/// <summary>
/// 這台電腦的 9 碼代碼（給對方念給資訊人員，用來在區網找到這台）。由 Windows 的機器識別碼（MachineGuid）
/// 加電腦名稱算雜湊而來：同一台電腦每次都一樣、重裝被控端也不變；用同一份映像複製的電腦改名後也不會撞號。
/// 代碼不是祕密，連線仍要密碼與對方同意。
/// </summary>
public static class AgentCode
{
    public static string ForThisComputer()
    {
        string? machineGuid = null;
        try
        {
            using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid") as string;
        }
        catch (Exception) { /* 讀不到就只用電腦名稱 */ }

        return FromSeed($"{machineGuid}|{Environment.MachineName}");
    }

    /// <summary>由任意字串算出 9 碼（第一碼不為 0，念的時候不會漏掉）。</summary>
    public static string FromSeed(string seed)
    {
        byte[] hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pcmr-agent-code-v1|" + seed));
        ulong value = BitConverter.ToUInt64(hash, 0);
        return (100_000_000UL + value % 900_000_000UL).ToString();
    }
}
