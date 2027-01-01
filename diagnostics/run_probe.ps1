param(
    [string]$Device = "bt",
    [int]$Seconds = 10,
    [ValidateSet("balanced", "lowcpu")]
    [string]$Tier = "balanced",
    [switch]$NoWav
)
$extra = if ($NoWav) { "--no-wav" } else { "" }
dotnet run --project "$PSScriptRoot\BtHfpProbe\BtHfpProbe.csproj" -c Release -- --device=$Device --seconds=$Seconds --tier=$Tier $extra
