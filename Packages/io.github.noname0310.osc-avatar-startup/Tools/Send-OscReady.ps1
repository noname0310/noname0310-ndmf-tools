# Send OSC true to VRChat on this computer. Press Ctrl+C to stop.
param(
    [ValidatePattern('\A[a-zA-Z0-9_.-]+(/[a-zA-Z0-9_.-]+)*\z')]
    [string]$Parameter = 'OSC/Ready',
    [ValidateRange(1, 65535)]
    [int]$Port = 9000,
    [switch]$Once
)

$ErrorActionPreference = 'Stop'
$address = "/avatar/parameters/$Parameter"
# OSC strings end with NUL and align to 4 bytes. The true tag has no payload.
# https://opensoundcontrol.stanford.edu/spec-1_0.html
$padding = [string]::new([char]0, 4 - ($address.Length % 4))
$packet = [Text.Encoding]::ASCII.GetBytes($address + $padding + ",T`0`0")
$udp = [Net.Sockets.UdpClient]::new()
try {
    if (-not $Once) { Write-Host "Sending $address every 200 ms to localhost port $Port. Press Ctrl+C to stop." }
    do {
        [void]$udp.Send($packet, $packet.Length, '127.0.0.1', $Port)
        if ($Once) { break }
        Start-Sleep -Milliseconds 200
    } while ($true)
} finally {
    $udp.Dispose()
}
