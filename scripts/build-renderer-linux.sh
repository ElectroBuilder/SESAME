#!/usr/bin/env bash
# Build the matching native FFL helper for Avalonia. This runs on the build host.
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
out="$repo/artifacts/renderer-linux"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
source_dir="$work/ffl"
git init -q "$source_dir"
git -C "$source_dir" fetch -q --depth=1 https://github.com/ariankordi/FFL-Testing 7f2b5731ca9c853422d49c59e631c5176cfc4b1e
git -C "$source_dir" checkout -q --detach FETCH_HEAD
git -C "$source_dir" submodule update --init --recursive --depth=1
# The renderer only serves the local application.
grep -q '= INADDR_ANY;' "$source_dir/src/RootTask.cpp"
sed -i 's/= INADDR_ANY;/= htonl(INADDR_LOOPBACK);/' "$source_dir/src/RootTask.cpp"
cmake -S "$source_dir" -B "$source_dir/build" -DNO_GLTF=ON -DRIO_USE_HEADLESS_GLFW=ON -DCMAKE_BUILD_TYPE=Release
cmake --build "$source_dir/build" --parallel 3 --target ffl_testing_2
mkdir -p "$out/fs"
install -m 755 "$source_dir/ffl_testing_2" "$out/ffl_testing_2"
cp -R "$source_dir/fs/content" "$out/fs/"
cp "$source_dir/LICENSE" "$out/FFL-Testing-LICENSE.txt"
test -s "$out/fs/content/models/body/body_switch_skeleton.csv"
