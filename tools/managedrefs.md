# Private managed reference packages

> **INFO**: Currently not applicable to https://github.com/BattletechModders/ModTek as main development for Unity 7 happens at https://github.com/BATTLETECH-Unofficial-Community-Update/ModTek. `BattletechModders/ModTek` still uses the archive-based CI/CD pipeline (`MANAGED_ARCHIVE_URL` / `MANAGED_ARCHIVE_PW`).

CI pins the existing private `battletech-ucu7-managedrefs` package at `1.0.2`.
It contains compile-only reference sets: Unity 7 under `ref/net10.0` and
retail under `references/retail`.
The `retail` set includes the game's Mono BCL assemblies (`mscorlib`,
`System`, `System.Core`, `System.Data`, `System.Xml`) alongside the game and Unity
assemblies so builds compile with `DisableImplicitFrameworkReferences=true`.
It records each input's SHA-256 in `ManagedFiles.sha256.tsv`. A separate
`battletech-retail-managedrefs` package was also published at `1.0.0`,
but the existing Unity 7 package's Actions grant is used by CI.

To make a bundle, run `python tools/managedrefs.py bundle UCU7_MANAGED VERSION
OUTPUT.nupkg --retail-managed RETAIL_MANAGED`.
Publish the new version to the organization's private GitHub NuGet feed using
an authorized package token, then update the CI pin. Individual profile packages
can be built with `python tools/managedrefs.py PROFILE MANAGED VERSION OUTPUT`,
where PROFILE is `retail` or `ucu7`. Never commit packages or tokens.
The package stays associated with the private BTUCU-Internal repository; the
ModTek Actions access is configured separately.

CI builds the Unity 7 variant against `ref/net10.0`. Compilation does not
establish that the output works in a player.
