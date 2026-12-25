using System.Globalization;
using System.Text;
using Gantry.Core.Abstractions;
using Gantry.Core.Ir;
using Gantry.Core.Model;
using Gantry.Core.Platform;

namespace Gantry.Transport.Shared;

// Shared command generation keeps Windows filesystem semantics independent of the transport.
internal static class WindowsFileCommands
{
    internal static ShellCommand WindowsStageDirectoryCommand(string path) =>
        new(WindowsScript(WindowsCreateStageDirectory(path)));

    private static string WindowsCreateStageDirectory(string path) => $$"""
            {{WindowsPathGuard}}
            $directory = Get-GantryFullPath {{path}}
            $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($directory))
            if ($drive.DriveFormat -ne 'NTFS') { throw 'The staging directory requires NTFS.' }
            $parent = [IO.Directory]::GetParent($directory)
            while ($null -ne $parent) {
                if (!$parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'Stage files under an existing directory without reparse points.'
                }
                $parent = $parent.Parent
            }
            {{WindowsNativeFile}}
            $current = [Security.Principal.WindowsIdentity]::GetCurrent()
            try { [Gantry.AtomicFile]::CreatePrivateDirectory($directory, $current.User.Value) }
            finally { $current.Dispose() }
            """;

    internal static ShellCommand WindowsStageFileCommand(string directory, int length) => new(WindowsScript($$"""
            {{WindowsCreateStageDirectory(directory)}}
            $file = [IO.File]::Open([IO.Path]::Combine($directory, 'file'), 'CreateNew', 'Write', 'None')
            try {
                $remaining = {{length.ToString(CultureInfo.InvariantCulture)}}
                $encoded = [char[]]::new({{ShellProtocol.PowerShellPayloadChunkSize / 3 * 4}})
                $writeFailure = $null
                [Console]::Write($__gantryPayloadReady)
                [Console]::Out.Flush()
                while ($remaining -gt 0) {
                    $count = [Math]::Min($remaining, {{ShellProtocol.PowerShellPayloadChunkSize}})
                    $width = 4 * [int][Math]::Ceiling($count / 3.0)
                    try {
                        if ([Console]::In.ReadBlock($encoded, 0, $width) -ne $width) { throw 'Incomplete file payload.' }
                        # Consume the payload even after a write error so the next command starts on a clean frame.
                        if ($null -eq $writeFailure) {
                            try {
                                $bytes = [Convert]::FromBase64CharArray($encoded, 0, $width)
                                try { $file.Write($bytes, 0, $bytes.Length) }
                                finally { [Array]::Clear($bytes, 0, $bytes.Length) }
                            } catch { $writeFailure = $_ }
                        }
                    } finally { [Array]::Clear($encoded, 0, $width) }
                    $remaining -= $count
                }
                if ($null -ne $writeFailure) { throw $writeFailure }
            } finally { $file.Dispose() }
            """));

    internal static ShellCommand WindowsPublishCommand(string source, string destination, FileRevision? expected,
        bool preserveStagedAccess = false, bool backup = false, bool backupInStage = false) =>
        new(WindowsScript($$"""
            {{WindowsPathGuard}}
            $source = Get-GantryFullPath {{source}}
            $destination = Get-GantryFullPath {{destination}}
            # A publication can also replace a sibling backup. Serialize all file
            # publications in the same directory, including direct writes to .bak.
            $parent = [IO.Path]::GetDirectoryName($destination)
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($parent.ToUpperInvariant())))
            } finally { $sha.Dispose() }
            $mutex = [Threading.Mutex]::new($false, ('Global\Gantry.Directory.' + $key))
            $locked = $false
            try {
                try { $locked = $mutex.WaitOne([TimeSpan]::FromSeconds(30)) }
                catch [Threading.AbandonedMutexException] { $locked = $true }
                if (!$locked) { throw 'Could not lock the destination directory.' }
                {{(backup && backupInStage ? WindowsWinRmBackupGuard : "")}}
                $sourceItem = Get-Item -LiteralPath $source -Force
                $target = $null
                try { $target = Get-Item -LiteralPath $destination -Force }
                catch [Management.Automation.ItemNotFoundException] {}
                if ($sourceItem.PSIsContainer -or ($sourceItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    ($null -ne $target -and ($target.PSIsContainer -or ($target.Attributes -band [IO.FileAttributes]::ReparsePoint)))) {
                    throw 'Atomic publication requires regular files.'
                }
                {{(expected is null ? "" : $$"""
                    $actual = if ($null -ne $target) { (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash } else { '' }
                    if ($actual -ine '{{expected.Sha256}}') { 'changed'; return }
                    """)}}
                {{WindowsNativeFile}}
                {{(preserveStagedAccess ? "" : """
                    # An empty sibling receives the destination directory's file inheritance.
                    $reference = [IO.Path]::Combine($parent, '.gantry-acl-' + [Guid]::NewGuid().ToString('N'))
                    $file = [IO.FileStream]::new($reference, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
                    try { [Gantry.AtomicFile]::SetInheritedDacl($source, $file.SafeFileHandle) }
                    finally { $file.Dispose() }
                    """)}}
                {{(backup ? WindowsBackupFile(backupInStage) : "")}}
                # REPLACE_EXISTING, without COPY_ALLOWED. This renames the staged file with its own DACL.
                if (![Gantry.AtomicFile]::Move($source, $destination, 1)) {
                    throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
                }
                'published'
            } finally {
                if ($locked) { $mutex.ReleaseMutex() }
                $mutex.Dispose()
            }
            """));

    private static string WindowsWinRmBackupGuard => $$"""
        {{WindowsDirectoryWalk}}
        {{WindowsStageDirectoryGuard}}
        $backupDirectory = [IO.Path]::GetDirectoryName($source)
        Assert-GantryStageDirectory $backupDirectory
        if ([IO.Path]::GetFileName($source) -cne 'file' -or
            ![string]::Equals([IO.Path]::GetPathRoot($source), [IO.Path]::GetPathRoot($destination), [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Backup requires a private staging file on the destination volume.'
        }
        if (Walk-GantryDirectory $backupDirectory $false) { throw 'The staging directory must exist.' }
        if (Walk-GantryDirectory $parent $false) { throw 'The backup parent must exist.' }
        """;

    private static string WindowsBackupFile(bool backupInStage) => $$"""
        if ($sourceItem.Attributes -band [IO.FileAttributes]::ReadOnly) {
            throw 'Backup publication requires a writable staged file.'
        }
        if ($null -ne $target) {
            {{(backupInStage ? "" : $$"""
                {{WindowsDirectoryWalk}}
                if (Walk-GantryDirectory $parent $false) { throw 'The backup parent must exist.' }
                """)}}
            $backup = $destination + '.bak'
            function Assert-GantryBackupPath([string] $path, [bool] $required) {
                $item = Find-GantryItem $path
                if ($null -eq $item -and $required) { throw 'The backup source must exist.' }
                if ($null -ne $item -and ($item -isnot [IO.FileInfo] -or
                    ($item.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::ReadOnly)))) {
                    throw 'Backup requires regular, writable files.'
                }
            }
            Assert-GantryBackupPath $destination $true
            Assert-GantryBackupPath $backup $false
            {{(backupInStage ? """
                # The controller knows this path even if the file channel is forcibly closed.
                # DeleteStagedFileAsync owns cleanup; it also runs after a failed publication.
                $backupStage = [IO.Path]::Combine($backupDirectory, 'backup')
                """ : """
                $backupDirectory = [IO.Path]::Combine($parent, '.gantry-backup-' + [Guid]::NewGuid().ToString('N'))
                $backupStage = [IO.Path]::Combine($backupDirectory, 'file')
                $current = [Security.Principal.WindowsIdentity]::GetCurrent()
                try { [Gantry.AtomicFile]::CreatePrivateDirectory($backupDirectory, $current.User.Value) }
                finally { $current.Dispose() }
                try {
                """)}}
                # Require the complete security descriptor, including the audit ACL.
                # If copying or reading it needs privileges we do not have, fail before publication.
                $acl = Get-Acl -LiteralPath $destination -Audit -WarningAction Stop
                $sections = [Security.AccessControl.AccessControlSections]::All
                $auditSection = [Security.AccessControl.AccessControlSections]::Audit
                $expectedAcl = $acl.GetSecurityDescriptorSddlForm($sections)
                [IO.File]::Copy($destination, $backupStage, $false)
                $stageAcl = Get-Acl -LiteralPath $backupStage -Audit -WarningAction Stop
                $copyAudit = $acl.AreAuditRulesProtected -ne $stageAcl.AreAuditRulesProtected -or
                    ![string]::Equals($acl.GetSecurityDescriptorSddlForm($auditSection),
                    $stageAcl.GetSecurityDescriptorSddlForm($auditSection), [StringComparison]::Ordinal)
                [Gantry.AtomicFile]::SetBackupSecurity($backupStage, $acl.GetSecurityDescriptorBinaryForm(),
                    $acl.AreAccessRulesProtected, $acl.AreAuditRulesProtected, $copyAudit)
                $copiedSecurity = Get-Acl -LiteralPath $backupStage -Audit -WarningAction Stop
                $copiedAcl = $copiedSecurity.GetSecurityDescriptorSddlForm($sections)
                if (![string]::Equals($expectedAcl, $copiedAcl, [StringComparison]::Ordinal) -or
                    $copiedSecurity.AreAccessRulesProtected -ne $acl.AreAccessRulesProtected -or
                    $copiedSecurity.AreAuditRulesProtected -ne $acl.AreAuditRulesProtected) {
                    throw 'Could not preserve the complete backup file ACL.'
                }
                $copiedItem = Get-Item -LiteralPath $backupStage -Force
                if ($copiedItem.Attributes -ne $target.Attributes -or $copiedItem.LastWriteTimeUtc -ne $target.LastWriteTimeUtc) {
                    throw 'Could not preserve backup file metadata.'
                }
                Assert-GantryBackupPath $destination $true
                Assert-GantryBackupPath $backup $false
                if (![Gantry.AtomicFile]::Move($backupStage, $backup, 1)) {
                    throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
                }
            {{(backupInStage ? "" : """
                } finally {
                    if ([IO.File]::Exists($backupStage)) {
                        [IO.File]::SetAttributes($backupStage, [IO.FileAttributes]::Normal)
                        [IO.File]::Delete($backupStage)
                    }
                    [IO.Directory]::Delete($backupDirectory, $false)
                }
                """)}}
        }
        """;

    private const string WindowsNativeFile = """
        if (-not ('Gantry.AtomicFile' -as [type])) {
            Add-Type -TypeDefinition @'
        using System;
        using System.ComponentModel;
        using System.Runtime.InteropServices;
        using Microsoft.Win32.SafeHandles;

        namespace Gantry
        {
            public static class AtomicFile
            {
                [StructLayout(LayoutKind.Sequential)]
                private struct SecurityAttributes
                {
                    public int Length;
                    public IntPtr Descriptor;
                    public int InheritHandle;
                }

                [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
                    CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
                private static extern bool ConvertDescriptor(string text, uint revision, out IntPtr descriptor, IntPtr size);

                [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);

                [DllImport("kernel32.dll")]
                private static extern IntPtr LocalFree(IntPtr memory);

                [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                public static extern bool Move(string source, string destination, uint flags);

                [DllImport("kernel32.dll", EntryPoint = "CreateSymbolicLinkW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                [return: MarshalAs(UnmanagedType.U1)]
                private static extern bool CreateSymbolicLink(string link, string target, uint flags);

                public static void CreateLink(string link, string target, bool directory)
                {
                    uint flags = directory ? 1u : 0u;
                    // Allow unprivileged creation on systems which support Developer Mode.
                    if (CreateSymbolicLink(link, target, flags | 2u))
                        return;
                    if (Marshal.GetLastWin32Error() == 87 && CreateSymbolicLink(link, target, flags))
                        return;
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode,
                    SetLastError = true, ExactSpelling = true)]
                private static extern bool SetFileSecurity(string path, uint information, IntPtr descriptor);

                [DllImport("advapi32.dll")]
                private static extern int GetSecurityInfo(SafeFileHandle handle, int objectType, uint information,
                    IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

                public static void SetInheritedDacl(string path, SafeFileHandle reference)
                {
                    const int fileObject = 1;
                    const uint dacl = 0x00000004;
                    const uint unprotectedDacl = 0x20000000;
                    IntPtr descriptor;
                    var result = GetSecurityInfo(reference, fileObject, dacl, IntPtr.Zero, IntPtr.Zero,
                        IntPtr.Zero, IntPtr.Zero, out descriptor);
                    if (result != 0)
                        throw new Win32Exception(result);

                    try
                    {
                        // Apply the prepared DACL directly without inheriting from the staging directory.
                        if (!SetFileSecurity(path, dacl | unprotectedDacl, descriptor))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally { LocalFree(descriptor); }
                }

                public static void SetBackupSecurity(string path, byte[] securityDescriptor,
                    bool protectedDacl, bool protectedSacl, bool copyAudit)
                {
                    const uint owner = 0x00000001;
                    const uint group = 0x00000002;
                    const uint dacl = 0x00000004;
                    const uint sacl = 0x00000008;
                    uint information = owner | group | dacl | (protectedDacl ? 0x80000000u : 0x20000000u);
                    // An already identical SACL does not need to be rewritten. If it differs,
                    // a failed privileged write must abort the backup.
                    if (copyAudit)
                        information |= sacl | (protectedSacl ? 0x40000000u : 0x10000000u);
                    var descriptor = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
                    try
                    {
                        // Preserve the original descriptor instead of inheriting the private directory DACL.
                        if (!SetFileSecurity(path, information, descriptor.AddrOfPinnedObject()))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally { descriptor.Free(); }
                }

                public static void CreatePrivateDirectory(string path, string userSid)
                {
                    var sddl = "D:P(A;OICI;FA;;;" + userSid + ")(A;OICI;FA;;;SY)";
                    IntPtr descriptor;
                    if (!ConvertDescriptor(sddl, 1, out descriptor, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    try
                    {
                        var attributes = new SecurityAttributes
                        {
                            Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                            Descriptor = descriptor,
                            InheritHandle = 0
                        };
                        if (!CreateDirectory(path, ref attributes))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally
                    {
                        LocalFree(descriptor);
                    }
                }
            }
        }
        '@
        }
        """;

    private static string WindowsFileItem(string path) => $$"""
        $path = {{path}}
        $item = $null
        try { $item = Get-Item -LiteralPath $path -Force }
        catch [Management.Automation.ItemNotFoundException] {}
        """;

    internal static ShellCommand ReadFileCommand(string literal) => new ShellCommand(WindowsScript($$"""
            {{WindowsFileItem(literal)}}
            if ($null -eq $item) { $global:LASTEXITCODE = 44; return }
            if ($item -isnot [IO.FileInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'The target path must name a regular file.'
            }
            try { $file = [IO.File]::Open($path, 'Open', 'Read', 'Read') }
            catch [IO.FileNotFoundException] { $global:LASTEXITCODE = 44; return }
            catch [IO.DirectoryNotFoundException] { $global:LASTEXITCODE = 44; return }
            try {
                $bytes = [byte[]]::new({{ShellProtocol.PowerShellPayloadChunkSize}})
                $encoded = [char[]]::new({{ShellProtocol.PowerShellPayloadChunkSize / 3 * 4}})
                try {
                    # Fill each chunk so only the last block has Base64 padding.
                    do {
                        $count = 0
                        while ($count -lt $bytes.Length) {
                            $read = $file.Read($bytes, $count, $bytes.Length - $count)
                            if ($read -eq 0) { break }
                            $count += $read
                        }
                        if ($count -gt 0) {
                            $width = [Convert]::ToBase64CharArray($bytes, 0, $count, $encoded, 0)
                            [Console]::Write($encoded, 0, $width)
                        }
                    } while ($count -eq $bytes.Length)
                } finally {
                    [Array]::Clear($bytes, 0, $bytes.Length)
                    [Array]::Clear($encoded, 0, $encoded.Length)
                }
            } finally { $file.Dispose() }
            """));

    internal static ShellCommand StatCommand(string literal) => new ShellCommand(WindowsScript($$"""
            {{WindowsFileItem(literal)}}
            if ($null -eq $item) { $global:LASTEXITCODE = 44; return }
            $length = 0
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $kind = 'SymbolicLink' }
            elseif ($item.PSIsContainer) { $kind = 'Directory' }
            elseif ($item -is [IO.FileInfo]) { $kind = 'File'; $length = $item.Length }
            else { $kind = 'Other' }
            [Console]::WriteLine($kind)
            [Console]::WriteLine($length.ToString([CultureInfo]::InvariantCulture))
            [Console]::WriteLine($item.LastWriteTimeUtc.Ticks.ToString([CultureInfo]::InvariantCulture))
            """));

    internal static ShellCommand DeleteFileCommand(string literal, bool apply) => new(WindowsScript($$"""
        {{WindowsPathGuard}}
        $requested = {{literal}}
        if ($requested -notmatch '^[a-zA-Z]:\\' -or
            [IO.Path]::GetFileName($requested) -in @('', '.') -or
            $requested.Substring(3) -match '[:*?"<>|\x00-\x1f]') {
            throw 'The path must name a file or symbolic link on a drive.'
        }
        $path = Get-GantryFullPath $requested
        {{WindowsNativeDelete}}
        if ([Gantry.FileRemoval]::Check($path, ${{(apply ? "true" : "false")}})) {
            [Console]::WriteLine('changed')
        } else {
            [Console]::WriteLine('unchanged')
        }
        """));

    private const string WindowsNativeDelete = """
        if (-not ('Gantry.FileRemoval' -as [type])) {
            Add-Type -TypeDefinition @'
        using System;
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.IO;
        using System.Runtime.InteropServices;
        using Microsoft.Win32.SafeHandles;

        namespace Gantry
        {
            public static class FileRemoval
            {
                private const uint ReadAttributes = 0x80;
                private const uint Traverse = 0x20;
                private const uint DeleteAccess = 0x10000;
                private const uint ShareRead = 1;
                private const uint OpenExisting = 3;
                private const uint OpenReparsePoint = 0x00200000;
                private const uint BackupSemantics = 0x02000000;
                private const uint Directory = 0x10;
                private const uint ReparsePoint = 0x400;
                private const uint SymbolicLink = 0xA000000C;
                private const int FileDispositionInfo = 4;
                private const int FileAttributeTagInfo = 9;
                private const uint DiskFileType = 1;

                [StructLayout(LayoutKind.Sequential)]
                private struct AttributeTag
                {
                    public uint Attributes;
                    public uint Tag;
                }

                [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
                    ExactSpelling = true, SetLastError = true)]
                private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
                    IntPtr security, uint disposition, uint flags, IntPtr template);

                [DllImport("kernel32.dll")]
                private static extern uint GetFileType(SafeFileHandle file);

                [DllImport("kernel32.dll", SetLastError = true)]
                private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
                    out AttributeTag info, int size);

                [DllImport("kernel32.dll", SetLastError = true)]
                private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass,
                    ref byte delete, int size);

                private static SafeFileHandle Open(string path, uint access)
                {
                    // Keep ancestor handles open without sharing write or delete access
                    // while opening descendants by name.
                    var file = CreateFile(path, access | ReadAttributes, ShareRead, IntPtr.Zero,
                        OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
                    if (!file.IsInvalid)
                        return file;
                    var error = Marshal.GetLastWin32Error();
                    file.Dispose();
                    if (error == 2 || error == 3)
                        return null;
                    throw new Win32Exception(error);
                }

                private static AttributeTag Inspect(SafeFileHandle file)
                {
                    if (GetFileType(file) != DiskFileType)
                        throw new IOException("The path must refer to a disk file.");
                    AttributeTag info;
                    if (!GetFileInformationByHandleEx(file, FileAttributeTagInfo, out info,
                        Marshal.SizeOf(typeof(AttributeTag))))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    return info;
                }

                public static bool Check(string path, bool apply)
                {
                    string root = Path.GetPathRoot(path);
                    string[] components = path.Substring(root.Length).Split('\\');
                    var ancestors = new List<SafeFileHandle>();
                    try
                    {
                        var parent = root;
                        for (int i = 0; i < components.Length; i++)
                        {
                            var ancestor = Open(parent, Traverse);
                            if (ancestor == null)
                                return false;
                            ancestors.Add(ancestor);
                            if ((Inspect(ancestor).Attributes & (Directory | ReparsePoint)) != Directory)
                                throw new IOException("The parent path must name a directory without reparse points.");
                            parent = Path.Combine(parent, components[i]);
                        }
                        using (var file = Open(path, apply ? DeleteAccess : 0))
                        {
                            if (file == null)
                                return false;
                            var info = Inspect(file);
                            if ((info.Attributes & (Directory | ReparsePoint)) != 0 && info.Tag != SymbolicLink)
                                throw new IOException("The path must name a file or symbolic link.");
                            byte delete = 1;
                            if (apply && !SetFileInformationByHandle(file, FileDispositionInfo, ref delete, sizeof(byte)))
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            return true;
                        }
                    }
                    finally
                    {
                        for (int i = ancestors.Count - 1; i >= 0; i--)
                            ancestors[i].Dispose();
                    }
                }
            }
        }
        '@
        }
        """;

    internal static ShellCommand DeleteStagedFileCommand(string path, string file) => new ShellCommand(WindowsScript($$"""
            if ([IO.Directory]::Exists({{path}})) {
                $item = Get-Item -LiteralPath {{path}} -Force
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid staging directory.' }
                [IO.File]::Delete({{file}})
                [IO.Directory]::Delete({{path}}, $false)
            }
            """));

    internal static ShellCommand DeleteWinRmStagedFileCommand(string path) => new(WindowsScript($$"""
            {{WindowsPathGuard}}
            {{WindowsDirectoryWalk}}
            {{WindowsStageDirectoryGuard}}
            $directory = Get-GantryFullPath {{path}}
            Assert-GantryStageDirectory $directory
            if (Walk-GantryDirectory $directory $false) { return }
            $file = [IO.Path]::Combine($directory, 'file')
            $backupStage = [IO.Path]::Combine($directory, 'backup')
            foreach ($path in @($file, $backupStage)) {
                $item = Find-GantryItem $path
                if ($null -ne $item -and ($item -isnot [IO.FileInfo] -or
                    ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
                    throw 'Invalid staging file.'
                }
            }
            $backupItem = Find-GantryItem $backupStage
            if ($null -ne $backupItem) {
                if ($backupItem.IsReadOnly) { $backupItem.IsReadOnly = $false }
                [IO.File]::Delete($backupStage)
            }
            $fileItem = Find-GantryItem $file
            if ($null -ne $fileItem) {
                if ($fileItem.IsReadOnly) { $fileItem.IsReadOnly = $false }
                [IO.File]::Delete($file)
            }
            [IO.Directory]::Delete($directory, $false)
            """));

    private const string WindowsStageDirectoryGuard = """
        function Assert-GantryStageDirectory([string] $directory) {
            if ([IO.Path]::GetFileName($directory) -cnotmatch '^\.gantry-[0-9a-fA-F]{32}$') {
                throw 'Invalid staging directory.'
            }
        }
        """;

    private const string WindowsPathGuard = """
        function Get-GantryFullPath([string] $path) {
            if (($path -split '[\\/]') -contains '..') { throw 'Parent path traversal is not supported.' }
            [IO.Path]::GetFullPath($path)
        }
        """;

    internal static string WindowsScript(string script) => $"& {{ $ErrorActionPreference = 'Stop';\n{script}\n}}";

    internal static ShellCommand ValidationCommand(string path, string template)
    {
        if (!FileValidationTemplate.IsValid(template, TargetOs.Windows))
            throw new ArgumentException("Expected exactly one unquoted standalone %s placeholder.", nameof(template));
        const string variable = "GANTRY_VALIDATION_PATH";
        var environment = new Dictionary<string, string> { [variable] = path };
        var body = template.Replace("%s", "$env:" + variable, StringComparison.Ordinal);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes($$"""
            $ErrorActionPreference = 'Stop'
            $PSNativeCommandUseErrorActionPreference = $true
            $global:LASTEXITCODE = 0
            try {
                & {
                {{body}}
                }
                $success = $?
            } catch {
                if ($_.Exception.GetType().Name -eq 'NativeCommandExitException') { exit $LASTEXITCODE }
                throw
            }
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            if (!$success) { exit 1 }
            exit 0
            """));
        return new ShellCommand(WindowsScript($$"""
            $executable = if ([IO.Path]::DirectorySeparatorChar -eq '/') { 'pwsh' }
                elseif ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
            # The child is authoritative for validation status. Route its diagnostic stderr
            # as text so the generic shell framing does not turn diagnostics into failure.
            $ErrorActionPreference = 'Continue'
            $PSNativeCommandUseErrorActionPreference = $false
            $global:LASTEXITCODE = $null
            & ([IO.Path]::Combine($PSHOME, $executable)) -NoLogo -NoProfile -NonInteractive -EncodedCommand '{{encoded}}' 2>&1 |
                ForEach-Object { if ($_ -is [Management.Automation.ErrorRecord]) { $_.ToString() } else { $_ } }
            if ($null -eq $LASTEXITCODE) { throw 'Could not launch the validator.' }
            """), environment);
    }

    private const string WindowsDirectoryWalk = """
        function Find-GantryItem([string] $path) {
            try { Get-Item -LiteralPath $path -Force }
            catch [Management.Automation.ItemNotFoundException] {}
        }
        function Walk-GantryDirectory([string] $path, [bool] $apply) {
            $root = [IO.Path]::GetPathRoot($path)
            $current = $root
            $changed = $false
            $components = @($path.Substring($root.Length).Split([char]'\') | Where-Object { $_ })
            foreach ($component in @('') + $components) {
                if ($component) { $current = [IO.Path]::Combine($current, $component) }
                $item = Find-GantryItem $current
                if ($null -eq $item) {
                    $changed = $true
                    if (!$apply) { return $true }
                    [void][IO.Directory]::CreateDirectory($current)
                    $item = Find-GantryItem $current
                }
                if ($null -eq $item -or !$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw 'The path must name a directory without reparse points.'
                }
            }
            return $changed
        }
        """;

    internal static ShellCommand WindowsDirectoryCommand(string path, bool apply) => new(WindowsScript($$"""
        {{WindowsPathGuard}}
        {{WindowsDirectoryWalk}}
        $path = Get-GantryFullPath {{path}}
        if (Walk-GantryDirectory $path ${{(apply ? "true" : "false")}}) { 'changed' } else { 'unchanged' }
        """));

    internal static ShellCommand WindowsSymlinkCommand(string path, string target, bool apply,
        bool allowMissingParent = false)
    {
        if (target.Any(char.IsControl))
            throw new ArgumentException("A Windows symbolic link target cannot contain control characters.", nameof(target));
        return new(WindowsScript($$"""
            {{WindowsPathGuard}}
            {{WindowsDirectoryWalk}}
            $path = Get-GantryFullPath {{path}}
            $parent = [IO.Path]::GetDirectoryName($path)
            $target = {{ShellProtocol.QuotePowerShell(target)}}
            if (Walk-GantryDirectory $parent $false) {
                {{(!apply && allowMissingParent ? "'changed'; return" : "$global:LASTEXITCODE = 47; return")}}
            }
            $item = Find-GantryItem $path
            if ($null -ne $item) {
                if (!($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.LinkType -ne 'SymbolicLink') {
                    throw 'The path must name a symbolic link.'
                }
                $actual = if ($null -ne $item.LinkTarget) { $item.LinkTarget } else { [string]$item.Target }
                if ([string]::Equals($actual, $target, [StringComparison]::Ordinal)) { 'unchanged'; return }
                $global:LASTEXITCODE = 48
                return
            }
            {{(apply ? WindowsCreateSymlink : "")}}
            'changed'
            """));
    }

    private static string WindowsCreateSymlink => $$"""
        {{WindowsNativeFile}}
        $directoryTarget = if ([IO.Path]::IsPathRooted($target)) { $target } else { [IO.Path]::Combine($parent, $target) }
        $isDirectory = [IO.Directory]::Exists($directoryTarget) -or $target.EndsWith('\')
        [Gantry.AtomicFile]::CreateLink($path, $target, $isDirectory)
        """;
}
