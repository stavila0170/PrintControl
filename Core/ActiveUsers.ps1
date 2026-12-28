function Get-PrintControlActiveUsers {
    param([switch]$IncludeDomain, [switch]$IncludeDisconnected)
    try {
        if (-not ('PrintControl.WindowsSessions' -as [type])) {
            Add-Type -ErrorAction Stop -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrintControl
{
    public static class WindowsSessions
    {
        private enum SessionState { Active = 0, Disconnected = 4 }
        private enum SessionInfo { UserName = 5, DomainName = 7 }

        [StructLayout(LayoutKind.Sequential)]
        private struct Session
        {
            public int Id;
            public IntPtr StationName;
            public SessionState State;
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version,
            out IntPtr sessions, out int count);

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId,
            SessionInfo info, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr buffer);

        public static string[] ReadActiveUsers(bool includeDomain, bool includeDisconnected)
        {
            IntPtr entries;
            int count;
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out entries, out count))
                throw new Win32Exception();

            var users = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                int size = Marshal.SizeOf(typeof(Session));
                for (int index = 0; index < count; index++)
                {
                    var session = (Session)Marshal.PtrToStructure(IntPtr.Add(entries, index * size), typeof(Session));
                    if (session.Id == 0 || (session.State != SessionState.Active &&
                        !(includeDisconnected && session.State == SessionState.Disconnected))) continue;
                    string user = ReadSessionInfo(session.Id, SessionInfo.UserName);
                    if (String.IsNullOrWhiteSpace(user)) continue;
                    if (includeDomain)
                    {
                        string domain = ReadSessionInfo(session.Id, SessionInfo.DomainName);
                        if (!String.IsNullOrWhiteSpace(domain)) user = domain + "\\" + user;
                    }
                    users.Add(user);
                }
            }
            finally { WTSFreeMemory(entries); }
            var result = new string[users.Count];
            users.CopyTo(result);
            return result;
        }

        private static string ReadSessionInfo(int sessionId, SessionInfo info)
        {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, info, out buffer, out bytes))
                throw new Win32Exception();
            try { return bytes > 0 ? Marshal.PtrToStringUni(buffer) : null; }
            finally { WTSFreeMemory(buffer); }
        }
    }
}
'@
        }
        # Preserve an empty array and distinguish it from a failed lookup.
        return ,([PrintControl.WindowsSessions]::ReadActiveUsers($IncludeDomain.IsPresent, $IncludeDisconnected.IsPresent))
    } catch {
        return $null
    }
}
