# Packaged desktop terminals can redirect AppData even when their child process
# reports no package identity. Check the actual directory handle, not the token.
function Get-SaftPhysicalDirectory([string]$Path) {
    if (!('SaftThings.Setup.NativeDirectory' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace SaftThings.Setup {
    public static class NativeDirectory {
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,
            StringBuilder path, uint length, uint flags);
        public static string Resolve(string path) {
            using (var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero)) {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var text = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0);
                if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (length >= text.Capacity) throw new InvalidOperationException("Resolved directory path is too long.");
                string result = text.ToString();
                return result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                    ? @"\\" + result.Substring(8)
                    : result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result.Substring(4) : result;
            }
        }
    }
}
'@
    }
    return [SaftThings.Setup.NativeDirectory]::Resolve($Path)
}
function Assert-SaftNativeStorageContext {
    $data=Join-Path $env:LOCALAPPDATA 'SaftThings'
    [void][IO.Directory]::CreateDirectory($data)
    # A real existing folder can be visible in the merged view while new writes
    # still redirect. Resolve a newly created, disposable child to test writes.
    $probe=Join-Path $data ('.setup-context-'+[Guid]::NewGuid().ToString('N'))
    try {
        [void][IO.Directory]::CreateDirectory($probe)
        $physical=Get-SaftPhysicalDirectory $probe
        if ($physical.TrimEnd('\') -ine [IO.Path]::GetFullPath($probe).TrimEnd('\')) {
            throw ('Windows is redirecting Saft Things data to '+[IO.Path]::GetDirectoryName($physical)+'. Close this installer and open install.cmd from File Explorer or a standalone Windows terminal. No application data was migrated or shared.')
        }
    } finally {
        if ([IO.Directory]::Exists($probe)) {[IO.Directory]::Delete($probe)}
    }
}
