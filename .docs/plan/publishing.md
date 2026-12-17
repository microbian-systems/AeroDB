# Publishing AeroDB

PRs target `main`. Merging runs CI without publishing packages. Only a newly
pushed version tag on a commit reachable from `main` starts a NuGet release.
The workflow accepts three or four numeric components and an optional
prerelease suffix. For example, `v1.2.3` produces `1.2.3`, and
`v1.2.3-rc.1` produces `1.2.3-rc.1`. Never move a published tag.

## Before a release

1. Verify the full CI run for the chosen commit and confirm release approval.
2. Verify the NuGet trusted publishing policy for the package owner, GitHub
   repository `microbian-systems/AeroDB`, workflow `publish-release.yml`, and
   an empty environment. Set the repository variable `NUGET_USER` to the
   NuGet profile with the policy. The workflow exchanges GitHub OIDC credentials
   for a short-lived key only after packing.
3. Run `./build/test-release-version.ps1`. For a local pack without publication,
   use `./build/nuget-pack.ps1 -VersionPrefix 1.2.3 -Stable` or replace
   `-Stable` with `-VersionSuffix rc.1`. Inspect packages in `build/nupkgs`.
4. Push only the approved tag and monitor the NuGet Release workflow. Verify
   package IDs, versions, symbols and the generated GitHub release. The
   workflow marks tags with a suffix as prereleases.

The old develop and manual preview workflows have been retired. Use a
prerelease tag to publish a preview.
