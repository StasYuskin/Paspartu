# Paspartu for Samsung TV

Paspartu displays 24 included landscape paintings and slideshows from an Immich album or a signed SMB 3.1.1 share. Press OK during playback to open settings. Use Up to reach the tabs, Left and Right to change tabs or options, and Back to return. Source edits are validated on return. Display options save immediately. Back during playback opens an exit prompt. Select Yes to quit or press Back to stay. A network warning closes after eight seconds or with OK or Back. The app runs in the foreground.

This 0.4.2 release contains the production Tizen .NET projects, resources, package locks, dependency source, license notices and build settings. It excludes developer accounts, test devices, private certificates, probes and unrelated platforms.

## Build

Install .NET SDK 8.0.426, the Tizen .NET workload with the API 9 TV target, Tizen Studio TV tools and Samsung Certificate Extension. From this directory run the following commands.

    dotnet restore src/FrameTV.App --locked-mode
    dotnet build src/FrameTV.App -c Release --no-restore

The TPK is under src/FrameTV.App/bin/Release/net6.0-tizen9.0. Use a compatible developer TV with developer mode enabled and your own Samsung TV author and distributor profile registered for your TV. Install that profile's device certificate using Device Manager. The SDK's default signature alone does not authorize installation on a Samsung retail TV.

## Replace the SMB library

The normal build uses unmodified SMBLibrary 1.5.8.1 from NuGet. The source in third_party/SMBLibrary-1.5.8.1.zip comes from [upstream revision 5826355](https://github.com/TalAloni/SMBLibrary/tree/582635541d2ec0c84eac5f66cbebd41e2d35c7ae) and includes the Utilities project. Extract it to a separate build directory. Make any changes there. For the upstream Release target on Windows, place ILRepack.exe in the ILRepack directory under the ProgramW6432 directory, as specified by SMBLibrary.csproj. From the extracted directory containing SMBLibrary and Utilities run

    dotnet build SMBLibrary/SMBLibrary.csproj -c Release -f netstandard2.0 -p:TargetFrameworks=netstandard2.0

Copy the resulting merged SMBLibrary/bin/Release/netstandard2.0/SMBLibrary.dll into a local directory of your choice. Use a fresh copy of Paspartu. The replacement changes the dependency graph and regenerates local lock files. Use the same absolute path for both commands.

    dotnet restore src/FrameTV.App --force-evaluate -p:SMBLibraryPath=/absolute/path/SMBLibrary.dll
    dotnet build src/FrameTV.App -c Release --no-restore -p:SMBLibraryPath=/absolute/path/SMBLibrary.dll

Compare bin/SMBLibrary.dll in the resulting TPK ZIP with your replacement before signing. For an independent installation, change both the package and appid in src/FrameTV.App/tizen-manifest.xml to a unique valid ID before building. A different signing identity cannot replace an existing signed installation. Do not uninstall an existing app unless you are willing to lose its data.

    tz pack --type tpk --sign-profile YOUR_PROFILE --base-pkg PATH_TO_BUILT_TPK --out-path custom.tpk
    sdb connect TV_ADDRESS:26101
    sdb -s TV_ADDRESS:26101 install custom.tpk

Use your own profile and device. See [Samsung TV device setup](https://developer.samsung.com/smarttv/develop/getting-started/using-sdk/tv-device.html). Preserve the SMB dialect and signing checks when changing library internals.

## Licenses and privacy

Original Paspartu code is under MIT. SMBLibrary is LGPL-3.0-or-later. You may modify, recombine and relink the library and reverse engineer the combined work to debug your modifications. Keep the notices and give recipients corresponding source and installation information when redistributing. See LICENSE and src/FrameTV.App/res/notices for all terms, and res/nature/manifest.json within that project for artwork credits. Third-party copyright notices remain intact.

The Nature source works offline. Daily refresh requests to api.nga.gov are enabled by default. Remote albums and shares connect directly to the chosen server. Use a restricted read-only account. Keep credentials, device IDs, photos, diagnostic logs and signed development packages out of public reports.
