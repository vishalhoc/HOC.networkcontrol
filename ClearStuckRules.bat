@echo off
:: Run this as Administrator to remove stuck WinNetControl firewall rules
:: Right-click → Run as administrator

echo Removing stuck WinNetControl firewall rules...

netsh advfirewall firewall delete rule name="WinNetControl_Block_WinNetControl_Out"
netsh advfirewall firewall delete rule name="WinNetControl_Block_WinNetControl_In"
netsh advfirewall firewall delete rule name="WinNetControl_Block_MsMpEng_In"

echo.
echo Remaining WinNetControl rules:
netsh advfirewall firewall show rule name=all | findstr "WinNetControl"

echo.
echo Done. Press any key to exit.
pause >nul
