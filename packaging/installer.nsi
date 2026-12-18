Unicode true
!include "MUI2.nsh"
!include "x64.nsh"
Name "XenoBoard"
OutFile "XenoBoard-Setup-x64.exe"
RequestExecutionLevel user
InstallDir "$LOCALAPPDATA\Programs\XenoBoard"
InstallDirRegKey HKCU "Software\XenoBoard" "InstallDir"
SetCompressor /SOLID lzma
!define MUI_ICON "xenoboard.ico"
!define MUI_UNICON "xenoboard.ico"
!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\XenoBoard.exe"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\XenoBoard"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "XenoBoard requires 64-bit Windows."
    Abort
  ${EndIf}
FunctionEnd

!macro Stop
  IfFileExists "$INSTDIR\XenoBoard.exe" 0 stopped
  IfFileExists "$INSTDIR\XenoBoard.runtimeconfig.json" 0 conflict
  ExecWait '"$INSTDIR\XenoBoard.exe" --stop --no-browser' $0
  StrCmp $0 "0" stopped
  conflict:
    MessageBox MB_ICONSTOP "Close XenoBoard and check the installation folder before continuing." /SD IDOK
    Abort
  stopped:
!macroend

Section "XenoBoard"
  !insertmacro Stop
  SetOutPath "$INSTDIR"
  File /r "payload\*.*"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\XenoBoard.lnk" "$INSTDIR\XenoBoard.exe"
  CreateShortcut "$SMPROGRAMS\XenoBoard.lnk" "$INSTDIR\XenoBoard.exe"
  WriteRegStr HKCU "Software\XenoBoard" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${ARP}" "DisplayName" "XenoBoard"
  WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\XenoBoard.exe"
  WriteRegStr HKCU "${ARP}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${ARP}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
SectionEnd

Section "Uninstall"
  !insertmacro Stop
  Delete "$DESKTOP\XenoBoard.lnk"
  Delete "$SMPROGRAMS\XenoBoard.lnk"
  DeleteRegKey HKCU "${ARP}"
  DeleteRegKey HKCU "Software\XenoBoard"
  !include "remove.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
