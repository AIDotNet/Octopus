# Octopus desktop on NixOS

This local derivation repackages the official Linux portable release for
`x86_64-linux` and `aarch64-linux`. Use the full repository checkout for the
icon and license. The commands below assume a Nixpkgs 26.05 channel.

From the repository root, build and start the desktop app with

```sh
nix-build ./packaging/nix
./result/bin/octopus
```

For a declarative installation, point the import at your checkout in a NixOS
module that receives `pkgs`.

```nix
environment.systemPackages = [
  (import /path/to/Octopus/packaging/nix { inherit pkgs; })
];
```

The desktop launcher uses the command `octopus`, which also names the standalone
CLI. Keep them in separate profiles if you need both. Configure a Secret Service
provider such as GNOME Keyring or KWallet in the desktop session to store secrets.
Install your preferred shell, Git and coding agents in your normal environment.

## Verify and update

Native builds check both executable interpreters, resolve linked libraries,
validate the desktop entry and check bundled plugins and skills. After building,
open a project, start a terminal and check that the file chooser works in your
desktop session. The build checks do not exercise the graphical session.

The Nix store is immutable. Update the pinned release through Nix and rebuild
instead of using the in-app updater. For a new release, set `version` and update
both hashes in `default.nix`. Check the two archive names and digests against
the official release metadata.

```sh
version=2.0.11
gh release view "v$version" --repo AIDotNet/Octopus --json assets \
  --jq '.assets[] | select(.name | test("^Octopus-[0-9.]+-linux-(x64|arm64)\\.tar\\.gz$")) | [.name, .digest] | @tsv'
for rid in linux-x64 linux-arm64; do
  url="https://github.com/AIDotNet/Octopus/releases/download/v$version/Octopus-$version-$rid.tar.gz"
  nix store prefetch-file --hash-type sha256 --json "$url"
done
```

The prefetch command requires the `nix-command` experimental feature. It prints
the SRI hash used by the derivation. GitHub displays the same digest in hex.
