[Standard.NT$ARCH$.10.0...19041]
%DeviceName%=Win10_Install, RelaxDeskVirtualDisplay

[Win10_Install.NT]
CopyFiles=UMDriverCopy

[Win10_Install.NT.hw]
AddReg=MyDevice_HardwareDeviceSettings

[Win10_Install.NT.Services]
AddService=WUDFRd,0x000001fa,Win10_Reflector

[Win10_Reflector]
DisplayName=%ReflectorName%
ServiceType=1
StartType=3
ErrorControl=1
ServiceBinary=%12%\WUDFRd.sys

[Win10_Install.NT.Wdf]
UmdfService=RelaxDeskVirtualDisplay,RelaxDeskVirtualDisplay_Install
UmdfServiceOrder=RelaxDeskVirtualDisplay
UmdfKernelModeClientPolicy=AllowKernelModeClients
