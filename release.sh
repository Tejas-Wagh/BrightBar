#!/bin/bash
# Builds both apps and puts the downloads in release/:
#   BrightBar-macOS.zip   (BrightBar.app, universal)
#   BrightBar-Windows.exe (Windows 10/11, needs nothing installed)
# Needs: Swift (Xcode or Command Line Tools) and the .NET SDK.
set -euo pipefail
cd "$(dirname "$0")"
rm -rf release && mkdir release

./macos/build.sh
ditto -c -k --keepParent macos/build/BrightBar.app release/BrightBar-macOS.zip

(cd windows && dotnet publish -c Release -o dist --nologo)
cp windows/dist/BrightBar.exe release/BrightBar-Windows.exe

ls -lh release
