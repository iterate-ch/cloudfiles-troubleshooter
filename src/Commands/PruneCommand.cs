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
	Task<int> ICommand<PruneCommandSettings>.ExecuteAsync(CommandContext context, PruneCommandSettings settings, CancellationToken cancellationToken)
	{
		if (settings.Confirm && Confirm($"About to recursively, permanently, and irrevocably delete everything in \"{settings.Path}\"."))
		{
			return Task.FromResult(0);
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
			WriteLine($"Pruning \"{path}\"");
			if (IsSyncRoot(path, out var states))
			{
				WriteLine($"Found sync-root flag. Cleaning dirty-flag.");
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
					_ = CfDisconnectSyncRoot(key);
				}
			}

			try
			{
				WriteLine($"Restoring default ACLs.");
				security.Persist(path, AccessControlSections.Access);
			}
			catch (Exception e)
			{
				WriteException(e);
			}

			try
			{
				WriteLine($"Stripping Read-Only flag.");
				File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
			}
			catch (Exception e)
			{
				WriteException(e);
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
					if (CfRegisterSyncRoot(
						PathInternal.EnsureExtendedPrefixIfNeeded(parent),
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
						CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_MARK_IN_SYNC_ON_ROOT | CF_REGISTER_FLAGS.CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT) is
						{
							Failed: true,
							Value: { } registerErrorCode
						})
					{
						WriteException(new Exception($"Failed registering parent \"{parent}\" for \"{path}\" as sync-root.", Marshal.GetExceptionForHR(registerErrorCode)));
					}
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
		var (attributes, reparseTag) = GetFileAttributesReparseTag(path);
		return ((state = CfGetPlaceholderStateFromAttributeTag(attributes, reparseTag)) & CF_PLACEHOLDER_STATE.CF_PLACEHOLDER_STATE_SYNC_ROOT) != 0;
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
