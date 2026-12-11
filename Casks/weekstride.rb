cask "weekstride" do
  version "0.9.0,75"
  sha256 "233b987abf618bed67c3997dc7b780c0b13cf1c7957661600864bd02fa58217f"

  url "https://github.com/zhutong1998/weekstride/releases/download/v#{version.csv.first}/weekstride-#{version.csv.first}-#{version.csv.second}-macos-arm64.zip"
  name "WeekStride"
  name "周程"
  desc "Local task planner with flexible work cycles and an optional API"
  homepage "https://github.com/zhutong1998/weekstride"

  depends_on arch: :arm64
  depends_on macos: :sonoma

  app "WeekStride.app"
end
