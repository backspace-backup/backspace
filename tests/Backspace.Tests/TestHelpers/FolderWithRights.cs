using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Backspace.Tests.TestHelpers;

/// <summary>New Windows folders made with the rights of a person's own places
/// outside their profile (U442). The rights are given as the folder is made;
/// no folder that is there is changed. Only this account is named, so they
/// hold for an administrator too (GitHub's machines).</summary>
internal static class FolderWithRights
{
    private const string Modify = "0x1301bf", Read = "0x1200a9";

    /// <summary>As a new folder on a second drive or under C:\: this account
    /// may add, change and delete files, but holds no right on the folder to
    /// delete whatever is in it ("Modify", not "Full control").</summary>
    internal static string Modifiable(string path) => Create(path, $"(A;OICI;{Modify};;;{{0}})");

    /// <summary>As C:\ itself: this account may add folders to it, not files,
    /// and may change what is in the folders below.</summary>
    internal static string LikeSystemDrive(string path) => Create(path, $"(A;OICI;{Read};;;{{0}})(A;;0x4;;;{{0}})(A;OICIIO;{Modify};;;{{0}})");

    /// <summary>As a shared folder: this account may add files and folders and
    /// does as it likes with those, but not with what others put there.</summary>
    internal static string Shared(string path) => Create(path, $"(A;OICI;{Read};;;{{0}})(A;;0x6;;;{{0}})(A;OICIIO;FA;;;CO)");

    /// <summary>A file this account may only read, in such a folder. Closing
    /// what is returned deletes it: nothing else could.</summary>
    internal static FileStream SomeoneElsesFile(string path, string text)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm($"D:P(A;;{Read};;;{WindowsIdentity.GetCurrent().User!.Value})", AccessControlSections.Access);
        var file = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose, security);
        file.Write(System.Text.Encoding.UTF8.GetBytes(text));
        file.Flush();
        return file;
    }

    /// <summary>This account may look only, and remove the folder itself, so
    /// the test can clear it away.</summary>
    internal static string ReadOnly(string path) => Create(path, $"(A;OICI;{Read};;;{{0}})(A;;SD;;;{{0}})");

    /// <summary>All of it, as in the profile.</summary>
    internal static string Own(string path) => Create(path, "(A;OICI;FA;;;{0})");

    private static string Create(string path, string entries)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm("D:P" + string.Format(entries, WindowsIdentity.GetCurrent().User!.Value), AccessControlSections.Access);
        new DirectoryInfo(path).Create(security);
        return path;
    }
}
