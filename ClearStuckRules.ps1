# Run this as Administrator
# Uses PowerShell's Remove-NetFirewallRule which bypasses the netsh 0x2 error

Write-Host "Removing stuck MsMpEng firewall rule..."

# Try exact name first
Remove-NetFirewallRule -Name "WinNetControl_Block_MsMpEng_In" -ErrorAction SilentlyContinue

# Also try display name match in case the rule name stored differently
Remove-NetFirewallRule -DisplayName "WinNetControl_Block_MsMpEng_In" -ErrorAction SilentlyContinue

# Remove any WinNetControl rule involving MsMpEng
Get-NetFirewallRule | Where-Object { $_.Name -like "*WinNetControl*MsMpEng*" -or $_.Name -like "*MsMpEng*WinNetControl*" } | ForEach-Object {
    Write-Host "Removing: $($_.Name)"
    $_ | Remove-NetFirewallRule
}

Write-Host ""
Write-Host "--- Remaining WinNetControl rules ---"
Get-NetFirewallRule | Where-Object { $_.Name -like "*WinNetControl*" } | Select-Object Name, Enabled, Direction, Action

Write-Host ""
Write-Host "Done."
