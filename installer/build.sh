#!/bin/bash
# Builds the zip and the installer for a release into release/. Runs in WSL.
# Usage: installer/build.sh <folder with Inno Setup's ISCC.exe, on a Windows drive>
set -euo pipefail
cd "$(dirname "$0")/.."
inno=$1
version=$(grep -oPm1 '(?<=<Version>)[^<]+' src/ScreenTranslate.csproj)
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
dotnet=$(command -v dotnet || echo "$HOME/.dotnet/dotnet")

rm -rf release && mkdir release
app=release/ScreenTranslate
"$dotnet" publish src -c Release -o $app
rm -f $app/*.lib

mkdir $app/licenses
cp LICENSE $app/LICENSE.txt
package() { grep -oPm1 "(?<=\"$1/)[0-9.]+(?=\")" $app/ScreenTranslate.deps.json; }
ort=$packages/microsoft.ml.onnxruntime/$(package Microsoft.ML.OnnxRuntime)
runtime=$packages/microsoft.netcore.app.runtime.win-x64/$(package runtimepack.Microsoft.NETCore.App.Runtime.win-x64)
cp "$ort/LICENSE" $app/licenses/onnxruntime.txt
cp "$ort/ThirdPartyNotices.txt" $app/licenses/onnxruntime-third-party.txt
cp "$packages/searchpioneer.lingua/$(package SearchPioneer.Lingua)/LICENSE" $app/licenses/lingua.txt
cp "$runtime/LICENSE.TXT" $app/licenses/dotnet.txt
cp "$runtime/THIRD-PARTY-NOTICES.TXT" $app/licenses/dotnet-third-party.txt

(cd release && python3 -c "import shutil; shutil.make_archive('ScreenTranslate-$version-win-x64', 'zip', '.', 'ScreenTranslate')")

# The compiler is a Windows program and is slow on files inside WSL, so it works from a copy beside itself.
work=$(mktemp -d "$inno/build.XXXX")
trap 'rm -rf "$work"' EXIT
cp -r $app installer/setup.iss src/app.ico "$work/"
"$inno/ISCC.exe" /Qp "/DVersion=$version" "/DSource=$(wslpath -w "$work")\\ScreenTranslate" "/DOutput=$(wslpath -w "$work")" "$(wslpath -w "$work")\\setup.iss"
cp "$work"/*-setup.exe release/
(cd release && sha256sum *.zip *.exe)
