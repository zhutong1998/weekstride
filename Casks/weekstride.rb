cask "weekstride" do
  version "0.10.0,76"
  sha256 "8d3e045bf6a0b34a7c4d5409f67e87f3f5fea39b24796b1033a45592b01eba15"

  url "https://github.com/zhutong1998/weekstride/releases/download/v#{version.csv.first}/weekstride-#{version.csv.first}-#{version.csv.second}-macos-arm64.zip"
  name "WeekStride"
  name "周程"
  desc "Local task planner with project logs, flexible work cycles, and an optional API"
  homepage "https://github.com/zhutong1998/weekstride"

  depends_on arch: :arm64
  depends_on macos: :sonoma

  app "WeekStride.app"
end
