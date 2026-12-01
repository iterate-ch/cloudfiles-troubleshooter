# Cloud Files Troubleshooter

## GitHub Action

Cleans up stale sync roots left behind by killed Cloud Files test runs on (self-hosted) Windows runners. Below `path`,
every directory named `SyncRoots` (input `prune`) is pruned and all sync roots of the runner user are unregistered
(`clean --root`). The step is skipped on non-Windows runners. The release matching the referenced tag is downloaded
into the runner tool cache.

```yaml
- name: Clean up stale sync roots
  uses: iterate-ch/cloudfiles-troubleshooter@v0.6.3
  with:
    path: ${{ github.workspace }}/windows/cloudfiles-test
```

Run it before `actions/checkout` (a stale sync root makes cleaning the workspace fail) and with `if: always()` after the
tests.

## License
Copyright (c) 2024  iterate GmbH

`CloudFiles Troubleshooter` is provided as-is under the GPLv3. For more information see LICENSE.md

Third Party licenses
* [`Spectre.Console.Cli`](https://github.com/spectreconsole/spectre.console), MIT licensed
