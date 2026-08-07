using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;

namespace System.IO;

internal static class PathInternal
{
	[return: NotNullIfNotNull(nameof(path))]
	public static string? EnsureExtendedPrefixIfNeeded(string? path)
	{
		return LocalUnsafeAccess(null, path);

		[UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EnsureExtendedPrefixIfNeeded")]
		[return: NotNullIfNotNull(nameof(path))]
		static extern string? LocalUnsafeAccess([UnsafeAccessorType("System.IO.PathInternal, System.Private.CoreLib")] object? typeHint, string? path);
	}

	internal static void SetAccessControl(this FileSystemInfo info, FileSystemSecurity security, AccessControlSections includeSections)
	{
		Persist(security, info.FullName, includeSections);
	}

	internal static void Persist(this FileSystemSecurity security, string fullName, AccessControlSections includeSections)
	{
		LocalUnsafeAccess(security, EnsureExtendedPrefixIfNeeded(fullName), includeSections);

		[UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Persist")]
		static extern void LocalUnsafeAccess(NativeObjectSecurity security, string name, AccessControlSections includeSections);
	}
}
