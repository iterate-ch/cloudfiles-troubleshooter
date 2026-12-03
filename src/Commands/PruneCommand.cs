using System.Runtime.InteropServices;
using System.Security.AccessControl;

using Spectre.Console;
using Spectre.Console.Cli;

using Windows.Storage;
using Windows.Storage.Provider;
using Windows.Win32.Storage.CloudFilters;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.SystemServices;

using FileAttributes = System.IO.FileAttributes;

namespace CloudFiles.Troubleshooter.Commands;

internal class PruneCommand : IAppCommand<PruneCommand.PruneCommandSettings>
{
	// Not part of the Win32 metadata, see RtlSetProcessPlaceholderCompatibilityMode
	private const sbyte PHCM_EXPOSE_PLACEHOLDERS = 2;

	Task<int> ICommand<PruneCommandSettings>.ExecuteAsync(CommandContext context, PruneCommandSettings settings, CancellationToken cancellationToken)
	{
		if (settings.Confirm && Confirm($"About to recursively, permanently, and irrevocably delete everything in \"{settings.Path}\"."))
		{
			return Task.FromResult(0);
		}

		// Processes disguise placeholders by default: a placeholder of a sync root without a connected provider then reports
		// neither the reparse point nor the cloud reparse tag, and is never detected.
		if (Windows.Wdk.PInvoke.RtlSetProcessPlaceholderCompatibilityMode(new(PHCM_EXPOSE_PLACEHOLDERS)) < 0)
		{
			WriteLine("Cannot expose placeholders to this process, stale placeholders may not be detected.");
		}

		DirectorySecurity security = new();
		security.SetAccessRuleProtection(false, true);

		GCHandle nameHandle = GCHandle.Alloc("Cloudfiles Troubleshooter", GCHandleType.Pinned);
		GCHandle versionHandle = GCHandle.Alloc("1.0.0.0", GCHandleType.Pinned);
		try
		{
			var fullPath = Path.GetFullPath(settings.Path);
			RunPrune(fullPath, fullPath);
		}
		catch (Exception e)
		{
			return Task.FromException<int>(e);
		}

		return Task.FromResult(0);

		unsafe void RunPrune(string parent, string path)
		{
			if (!Path.Exists(path))
			{
				// Deleted while reverting the placeholders of an unregistered sync root, see below
				return;
			}

			WriteLine($"Pruning \"{path}\"");
			WriteLine($"Restoring default ACLs and stripping Read-Only flag.");
			Unprotect(path, false);

			if (IsSyncRoot(path, out var states))
			{
				WriteLine($"Found sync-root flag. Cleaning dirty-flag.");
				ConnectAndDisconnect(path);
			}
			else if (states != CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_NO_STATES
				&& GetPlaceholderState(parent) == CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_NO_STATES)
			{
				// A placeholder in a plain folder: the folder was a sync root, unregistered after its provider was killed.
				// Deleting fails with "provider not running" / "provider exited unexpectedly" until a provider connects
				// again. Register and connect once, unregistering then reverts the placeholders and deletes the dehydrated
				// ones. A placeholder with a read-only ACL is not reverted, and its ACL can only be reset while connected.
				WriteLine($"Placeholder of unregistered sync root \"{parent}\", reconnecting it.");
				if (RegisterSyncRoot(parent, CF_REGISTER_FLAGS.CF_REGISTER_FLAG_NONE))
				{
					ConnectAndDisconnect(parent, () => Unprotect(parent, true));
					_ = CfUnregisterSyncRoot(PathInternal.EnsureExtendedPrefixIfNeeded(parent));
					if (!Path.Exists(path))
					{
						return;
					}

					states = GetPlaceholderState(path);
				}
			}

			if (states != CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_NO_STATES)
			{
				CF_SYNC_ROOT_BASIC_INFO info;
				if (CfGetSyncRootInfoByPath(PathInternal.EnsureExtendedPrefixIfNeeded(path), CF_SYNC_ROOT_INFO_CLASS.CF_SYNC_ROOT_INFO_BASIC, &info, (uint)Marshal.SizeOf(info)) is
					{
						Failed: true,
						Value: { } syncRootInfoErrorCode
					})
				{
					WriteLine($"Path is not part of Sync Root, temporarily creating one.");
					_ = RegisterSyncRoot(parent, CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE);
				}

				using var file = CreateFile(
					PathInternal.EnsureExtendedPrefixIfNeeded(path),
					(uint)FILE_ACCESS_RIGHTS.WRITE_DAC,
					(FILE_SHARE_MODE)7,
					null,
					FILE_CREATION_DISPOSITION.OPEN_EXISTING,
					FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
					null);
				if (file.IsInvalid)
				{
					WriteException(new Exception($"Can't open file \"{path}\" for update placeholder operation.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error())));
				}
				else if (CfUpdatePlaceholder(
					file,
					default,
					default,
					default,
					CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DISABLE_ON_DEMAND_POPULATION) is
				{
					Failed: true,
					Value: { } updatePlaceholderErrorCode
				})
				{
					WriteException(new Exception($"Failed disabling ondemand population and marking in-sync for placeholder \"{path}\" ", Marshal.GetExceptionForHR(updatePlaceholderErrorCode)));
				}
			}

			if (Directory.Exists(path))
			{
				try
				{
					foreach (var subitem in Directory.EnumerateFileSystemEntries(path))
					{
						try
						{
							RunPrune(path, subitem);
						}
						catch (Exception e)
						{
							WriteException(new Exception($"Cleaning \"{subitem}\"", e));
						}
					}
				}
				catch (Exception e)
				{
					WriteException(new Exception($"Cannot list \"{path}\"", e));
				}

				try
				{
					if (StorageProviderSyncRootManager.GetSyncRootInformationForFolder(
						StorageFolder.GetFolderFromPathAsync(path).GetAwaiter().GetResult()) is { } syncRootInfo)
					{
						StorageProviderSyncRootManager.Unregister(syncRootInfo.Id);
					}
				}
				catch { }

				_ = CfUnregisterSyncRoot(PathInternal.EnsureExtendedPrefixIfNeeded(path));
				Directory.Delete(path, true);
			}
			else
			{
				File.Delete(path);
			}
		}

		void Unprotect(string path, bool recurse)
		{
			try
			{
				security.Persist(path, AccessControlSections.Access);
			}
			catch (Exception e)
			{
				WriteException(e);
			}

			try
			{
				File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
				if (recurse && Directory.Exists(path))
				{
					foreach (var subitem in Directory.EnumerateFileSystemEntries(path))
					{
						Unprotect(subitem, true);
					}
				}
			}
			catch (Exception e)
			{
				WriteException(e);
			}
		}

		unsafe void ConnectAndDisconnect(string path, Action? whileConnected = null)
		{
			if (CfConnectSyncRoot(
				PathInternal.EnsureExtendedPrefixIfNeeded(path),
				NoneCallbackRegistration,
				null,
				CF_CONNECT_FLAGS.CF_CONNECT_FLAG_NONE,
				out var key) is
				{
					Failed: true,
					Value: { } connectErrorCode
				})
			{
				WriteException(new Exception($"CloudFiles connect attempt to \"{path}\" failed", Marshal.GetExceptionForHR(connectErrorCode)));
			}
			else
			{
				whileConnected?.Invoke();
				_ = CfDisconnectSyncRoot(key);
			}
		}

		unsafe bool RegisterSyncRoot(string path, CF_REGISTER_FLAGS flags)
		{
			if (CfRegisterSyncRoot(
				PathInternal.EnsureExtendedPrefixIfNeeded(path),
				new()
				{
					StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
					ProviderId = Guid.Empty,
					ProviderName = (char*)nameHandle.AddrOfPinnedObject(),
					ProviderVersion = (char*)versionHandle.AddrOfPinnedObject()
				},
				new()
				{
					StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
					HardLink = CF_HARDLINK_POLICY.CF_HARDLINK_POLICY_NONE,
					Hydration =
					{
						Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL,
						Modifier = CF_HYDRATION_POLICY_MODIFIER.CF_HYDRATION_POLICY_MODIFIER_NONE
					},
					Population =
					{
						Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_FULL,
						Modifier = CF_POPULATION_POLICY_MODIFIER.CF_POPULATION_POLICY_MODIFIER_NONE
					},
					InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_ALL,
					PlaceholderManagement = CF_PLACEHOLDER_MANAGEMENT_POLICY.CF_PLACEHOLDER_MANAGEMENT_POLICY_DEFAULT
				},
				flags | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT) is
				{
					Failed: true,
					Value: { } registerErrorCode
				})
			{
				WriteException(new Exception($"Failed registering \"{path}\" as sync-root.", Marshal.GetExceptionForHR(registerErrorCode)));
				return false;
			}

			return true;
		}
	}

	ValidationResult IAppCommand<PruneCommandSettings>.Validate(CommandContext context, PruneCommandSettings settings)
	{
		if (settings.WhatIf)
		{
			return ValidationResult.Error("WhatIf not supported");
		}

		return ValidationResult.Success();
	}

	private static bool IsSyncRoot(string path, out CF_PLACEHOLDER_STATE state)
	{
		return ((state = GetPlaceholderState(path)) & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_SYNC_ROOT) != 0;
	}

	private static CF_PLACEHOLDER_STATE GetPlaceholderState(string path)
	{
		var (attributes, reparseTag) = GetFileAttributesReparseTag(path);
		return CfGetPlaceholderStateFromAttributeTag(attributes, reparseTag);
	}

	private static unsafe (uint Attributes, uint ReparseTag) GetFileAttributesReparseTag(string path)
	{
		FILE_STAT_INFORMATION info;
		fixed (char* fileName = PathInternal.EnsureExtendedPrefixIfNeeded(path))
		{
			if (!GetFileInformationByName(
				fileName,
				FILE_INFO_BY_NAME_CLASS.FileStatByNameInfo,
				&info,
				(uint)sizeof(FILE_STAT_INFORMATION)))
			{
				WriteException(new Exception($"Cannot determine placeholder state of \"{path}\".", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error())));
				return default;
			}
		}

		return (info.FileAttributes, info.ReparseTag);
	}

	private class PruneCommandSettings : AppCommandSettings
	{
		[CommandArgument(0, "<Path>")]
		public required string Path { get; init; }
	}
}
