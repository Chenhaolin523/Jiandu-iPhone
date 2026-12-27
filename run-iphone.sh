#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")"
if [[ "$(uname -s)" != Darwin ]]; then
  echo "请在安装了 Xcode 的 Mac 上运行。"
  exit 1
fi
if [[ $# -lt 2 || $# -gt 3 ]]; then
  echo "用法  bash run-iphone.sh 设备UDID 你的BundleID [描述文件UUID]"
  echo "已连接的设备如下"
  xcrun xctrace list devices
  exit 2
fi
udid="$1"
bundle="$2"
if [[ ! "$udid" =~ ^[0-9a-fA-F-]{16,50}$ || ! "$bundle" =~ ^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$ ]]; then
  echo "请检查设备 UDID 和 Bundle ID。"
  exit 2
fi
command -v dotnet >/dev/null || { echo "请先安装 .NET 10 SDK"; exit 1; }
xcodebuild -version
dotnet --version
security find-identity -v -p codesigning
flags=()
if [[ $# == 3 ]]; then
  flags+=("-p:CodesignProvision=$3")
fi
dotnet build JianDu/JianDu.csproj -t:Run -f net10.0-ios -c Debug -r ios-arm64 \
  "-p:ApplicationId=$bundle" "-p:_DeviceName=$udid" \
  "-p:CodesignKey=Apple Development" ${flags[@]+"${flags[@]}"}