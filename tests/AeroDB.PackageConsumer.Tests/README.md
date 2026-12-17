# AeroDB.Sable package-consumer regression

This is deliberately a separate test project with **no `ProjectReference`** to
`AeroDB.Sable` or `AeroDB.SourceGenerators`. It models a downstream application
that can only see the locally packed `AeroDB.Sable` NuGet package.

The test defines a consumer-owned `SableDocument<long>` and verifies that the
package's source-generator analyzer asset registers a generated materializer.
`MetadataRegistry.TryMaterialize` returns `false` when that analyzer was not
present. This test was first observed failing before the packaging fix, and now
passes against a fresh local package containing the compiler extension assets.

From the AeroDB repository root, run the coordinator once other builds have finished.

```powershell
./build/test-all.ps1 -Configuration Release -PackageConsumerOnly
```

The coordinator packs Sable, determines the package version from the new
package filename and supplies it to both restore and execution. Source mapping
requires Sable to come from the temporary local feed. An isolated
`NUGET_PACKAGES` cache prevents a previous build of the same version from
masking the new package. The coordinator restores the previous environment
and cleans up the feed and cache after the test.

With `-NoBuild`, build the Release solution first. The coordinator reuses
that Sable build and still restores and builds the independent consumer,
which is intentionally absent from the solution. The complete
`./build/test-all.ps1 -Configuration Release -NoBuild` run performs this
check after the source-based suites. Neither command publishes a package.
