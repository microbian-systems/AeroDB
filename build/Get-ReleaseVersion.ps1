param([Parameter(Mandatory)][string]$Tag)
# New tags are canonical SemVer. Legacy four-part versions are read only for comparison.
if ($Tag -cnotmatch '\Av(?<prefix>(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2})(?:-(?<suffix>[0-9a-z-]+(?:\.[0-9a-z-]+)*))?\z') {
    throw 'Expected a version tag such as v1.2.3 or v1.2.3-rc.1.'
}
$prefix = $Matches.prefix
$suffix = [string]$Matches.suffix
if ($suffix -match '(^|\.)0[0-9]+(\.|$)') { throw 'A numeric prerelease identifier cannot have leading zeros.' }
@{ VersionPrefix = $prefix; VersionSuffix = $suffix }
