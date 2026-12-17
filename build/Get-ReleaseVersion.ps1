param([Parameter(Mandatory)][string]$Tag)
# NuGet package versions include the four-component format already used by this repository.
if ($Tag -cnotmatch '\Av(?<prefix>(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2,3})(?:-(?<suffix>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z') {
    throw 'Expected a version tag such as v1.2.3 or v1.2.3-rc.1.'
}
$prefix = $Matches.prefix
$suffix = [string]$Matches.suffix
if ($suffix -match '(^|\.)0[0-9]+(\.|$)') { throw 'A numeric prerelease identifier cannot have leading zeros.' }
@{ VersionPrefix = $prefix; VersionSuffix = $suffix }
