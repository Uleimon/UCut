; UCut installer (NSIS). Built with: makensis -DVERSION=x.y.z -DSOURCE=<publish folder> installer/UCut.nsi
; Installs for the current user (no admin rights), with start menu and desktop shortcut and a normal uninstaller.
Unicode true
!include "MUI2.nsh"

!ifndef VERSION
  !define VERSION "0.14.0"
!endif
!ifndef SOURCE
  !define SOURCE "..\publish\UClip"
!endif
!ifndef OUTFILE
  !define OUTFILE "..\publish\UClip-Setup-${VERSION}.exe"
!endif

Name "UClip"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\UClip"
InstallDirRegKey HKCU "Software\UClip" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
BrandingText "UClip ${VERSION}"

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "UClip"
VIAddVersionKey "FileDescription" "UClip Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Uleimon"

!define MUI_ICON "..\src\UCut.Desktop\Assets\ucut.ico"
!define MUI_UNICON "..\src\UCut.Desktop\Assets\ucut.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "UClip ${VERSION} installieren"
!define MUI_WELCOMEPAGE_TEXT "UClip (früher UCut) macht aus deinen Clips fertige Shorts: Schnitt, Untertitel, Logo, Titel und Hashtags. Mit Galerie, Schnittraum und Twitch-Import.$\r$\n$\r$\nAdmin-Rechte sind nicht nötig."
!define MUI_FINISHPAGE_RUN "$INSTDIR\UClip.exe"
!define MUI_FINISHPAGE_RUN_TEXT "UClip jetzt starten"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!define MUI_COMPONENTSPAGE_NODESC
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "German"

!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\UClip"

Section "UClip" SecMain
  SectionIn RO
  ; A running UCut would lock its files.
  nsExec::Exec 'taskkill /IM UClip.exe /F'
  nsExec::Exec 'taskkill /IM UCut.exe /F'
  nsExec::Exec 'taskkill /IM ucut-cli.exe /F'
  Sleep 1000
  ; UCut is now called UClip: the old UCut program (folder, shortcuts, uninstall entry) goes away.
  ; Settings, clips, music and accounts in %APPDATA%\UCut stay and are used by UClip.
  ReadRegStr $0 HKCU "Software\UCut" "InstallDir"
  StrCmp $0 "" +3 0
    IfFileExists "$0\UCut.exe" 0 +2
      RMDir /r "$0"
  IfFileExists "$LOCALAPPDATA\Programs\UCut\UCut.exe" 0 +2
    RMDir /r "$LOCALAPPDATA\Programs\UCut"
  Delete "$DESKTOP\UClip.lnk"
  RMDir /r "$SMPROGRAMS\UClip"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\UCut"
  DeleteRegKey HKCU "Software\UCut"
  DeleteRegKey HKCU "Software\Classes\Applications\UCut.exe"
  ; A new version replaces the old one completely: the program folder is emptied first, so no old files stay behind.
  ; Settings, accounts, clips and downloaded tools live elsewhere (%APPDATA%\UCut, %LOCALAPPDATA%\UCut, Videos) and stay.
  IfFileExists "$INSTDIR\UClip.exe" 0 +2
    RMDir /r "$INSTDIR"
  SetOutPath "$INSTDIR"
  File /r "${SOURCE}\*.*"
  WriteUninstaller "$INSTDIR\Deinstallieren.exe"

  CreateDirectory "$SMPROGRAMS\UClip"
  CreateShortcut "$SMPROGRAMS\UClip\UClip.lnk" "$INSTDIR\UClip.exe" "" "$INSTDIR\UClip.exe" 0
  CreateShortcut "$SMPROGRAMS\UClip\UClip deinstallieren.lnk" "$INSTDIR\Deinstallieren.exe"

  WriteRegStr HKCU "Software\UClip" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "UClip"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "Uleimon"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\UClip.exe"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Deinstallieren.exe"'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1

  ; "Öffnen mit → UClip" for videos.
  WriteRegStr HKCU "Software\Classes\Applications\UClip.exe\shell\open\command" "" '"$INSTDIR\UClip.exe" "%1"'
  WriteRegStr HKCU "Software\Classes\Applications\UClip.exe\SupportedTypes" ".mp4" ""
  WriteRegStr HKCU "Software\Classes\Applications\UClip.exe\SupportedTypes" ".mkv" ""
  WriteRegStr HKCU "Software\Classes\Applications\UClip.exe\SupportedTypes" ".mov" ""
SectionEnd

Section "Verknüpfung auf dem Desktop" SecDesktop
  CreateShortcut "$DESKTOP\UClip.lnk" "$INSTDIR\UClip.exe" "" "$INSTDIR\UClip.exe" 0
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /IM UClip.exe /F'
  Delete "$DESKTOP\UClip.lnk"
  RMDir /r "$SMPROGRAMS\UClip"
  RMDir /r "$INSTDIR"
  DeleteRegKey HKCU "${UNINST_KEY}"
  DeleteRegKey HKCU "Software\UClip"
  DeleteRegKey HKCU "Software\Classes\Applications\UClip.exe"
  ; Settings (%APPDATA%\UCut) and your clips stay.
SectionEnd
