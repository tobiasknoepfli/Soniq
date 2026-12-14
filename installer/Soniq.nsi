; Soniq installer (per-user, no admin needed)
; Build:  dotnet publish ..\Soniq\Soniq.csproj -c Release -r win-x64 --self-contained false -o ..\publish
;         makensis Soniq.nsi

Unicode true
!include "MUI2.nsh"
!include "FileFunc.nsh"

!define APP_NAME "Soniq"
!define APP_VERSION "2.2.0"
!define APP_EXE "Soniq.exe"
!define PUBLISH_DIR "..\publish"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APP_NAME}"
!define DOTNET_URL "https://dotnet.microsoft.com/download/dotnet/10.0"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "Soniq-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\${APP_NAME}"
InstallDirRegKey HKCU "Software\${APP_NAME}" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma

!define MUI_ICON "..\Soniq\logo.ico"
!define MUI_UNICON "..\Soniq\logo.ico"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ; Soniq is framework-dependent: it needs the .NET 10 Desktop Runtime (x64).
  FindFirst $0 $1 "$PROGRAMFILES64\dotnet\shared\Microsoft.WindowsDesktop.App\10.*"
  FindClose $0
  StrCmp $1 "" 0 done
    MessageBox MB_YESNO|MB_ICONEXCLAMATION "Soniq needs the .NET 10 Desktop Runtime (x64), which is not installed.$\r$\n$\r$\nOpen the download page now? (You can continue the installation and install the runtime afterwards.)" IDNO done
    ExecShell "open" "${DOTNET_URL}"
  done:
FunctionEnd

Section "Install"
  ; Close a running instance so files can be replaced.
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  SetOutPath "$INSTDIR"
  File /r "${PUBLISH_DIR}\*.*"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"

  WriteRegStr HKCU "Software\${APP_NAME}" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${APP_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" $0
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  Delete "$SMPROGRAMS\${APP_NAME}.lnk"
  Delete "$DESKTOP\${APP_NAME}.lnk"
  ; Only wipe the folder recursively when it is our own folder (never a shared one the user picked).
  ${GetFileName} "$INSTDIR" $0
  StrCmp $0 "${APP_NAME}" 0 +3
    RMDir /r "$INSTDIR"
    Goto +3
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${UNINST_KEY}"
  DeleteRegKey HKCU "Software\${APP_NAME}"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "${APP_NAME}"
SectionEnd
