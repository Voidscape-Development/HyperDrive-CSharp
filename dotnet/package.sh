#!/usr/bin/env bash
# Publishes the C# HyperDrive for a runtime (win-x64, linux-x64...) as one self-contained
# executable and bundles it with the folders it serves and reads at runtime, as
# scripts/gen_release.ps1 does for the Python release. Run from anywhere, with git and zip:
#   dotnet/package.sh linux-x64 [output folder, default dotnet/artifacts]
# Makes HyperDrive-dotnet-<rid>.zip (Windows) or .tar.gz (keeps the executable bit).
set -euo pipefail

rid=${1:?Usage: package.sh <runtime identifier> [output folder]}
repo=$(cd "$(dirname "$0")/.." && pwd)
out=$(mkdir -p "${2:-$repo/dotnet/artifacts}" && cd "${2:-$repo/dotnet/artifacts}" && pwd)
name="HyperDrive-dotnet-$rid"
bundle="$out/$name/HyperDrive"
rm -rf "${out:?}/$name" "$out/$name.zip" "$out/$name.tar.gz"
mkdir -p "$bundle"

# The desktop app, with the web server in it. The native libraries (SkiaSharp, SQLite) go inside
# the executable (IncludeNativeLibrariesForSelfExtract in HyperDrive.App.csproj), named
# HyperDrive like the Python release's
dotnet publish "$repo/dotnet/src/HyperDrive.App" -c Release -r "$rid" --self-contained \
  -p:PublishSingleFile=true -p:DebugType=None -o "$out/$name/publish"
for file in "$out/$name/publish/"HyperDrive.App*; do
  cp "$file" "$bundle/HyperDrive${file##*HyperDrive.App}"
done

cd "$repo"
cp -r assets "$bundle/assets"
# The layouts without the downloaded game images and screenshots, and without symlinks
mkdir -p "$bundle/layout"
tar -C layout --exclude=./game_images --exclude=./game_screenshots -cf - . | tar -C "$bundle/layout" -xf -
find "$bundle/layout" -type l -delete
mkdir -p "$bundle/stage_strike_app"
cp -r stage_strike_app/build "$bundle/stage_strike_app/build"
# The program's translations, round names and languages, and the start.gg queries: the files
# of src that aren't Python or Qt
mkdir -p "$bundle/src/TournamentDataProvider"
cp -r src/i18n "$bundle/src/i18n"
rm -f "$bundle"/src/i18n/*.py "$bundle"/src/i18n/*.qm
cp src/TournamentDataProvider/*.txt "$bundle/src/TournamentDataProvider/"
# The in-app guide's pages
mkdir -p "$bundle/docs"
cp -r docs/wiki "$bundle/docs/wiki"
# Only the files committed to user_data: running the program writes the user's own files there,
# and those mustn't ship and overwrite the user's
git -c core.quotepath=off ls-files -z -- user_data | while IFS= read -r -d '' file; do
  mkdir -p "$bundle/$(dirname "$file")"
  cp "$file" "$bundle/$file"
done
cp LICENSE "$bundle/LICENSE"

cd "$out/$name"
if [[ $rid == win-* ]]; then
  zip -qr "$out/$name.zip" HyperDrive
else
  tar -czf "$out/$name.tar.gz" HyperDrive
fi
echo "$out/$name.$([[ $rid == win-* ]] && echo zip || echo tar.gz)"
