Target amd64-unicode
RequestExecutionLevel admin
ManifestSupportedOS all
SetCompressor /SOLID lzma
SetCompressorDictSize 16

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "WinVer.nsh"
!include "x64.nsh"

!ifndef PAYLOAD
  !error "Define PAYLOAD as the absolute Windows x64 build directory"
!endif
!ifndef OUTPUT
  !error "Define OUTPUT as the absolute Setup.exe path"
!endif

!ifndef VERSION
  !define VERSION "1.6.10"
!endif

!define PRODUCT_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\NetZapretFork"
Name "NetZapret"
OutFile "${OUTPUT}"
InstallDir "$PROGRAMFILES64\NetZapret"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "NetZapret"
VIAddVersionKey "FileDescription" "NetZapret desktop and network engines setup"
VIAddVersionKey "FileVersion" "${VERSION}.0"
VIAddVersionKey "CompanyName" "HikariRisser"
VIAddVersionKey "LegalCopyright" "NetZapret contributors, MIT License"

!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "English"

Var InstallAccount

Function .onInit
  SetRegView 64
  SetShellVarContext all
  ${IfNot} ${AtLeastWin10}
  ${OrIfNot} ${IsNativeAMD64}
    MessageBox MB_ICONSTOP "NetZapret requires Windows 10 or later on x64." /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  StrCpy $INSTDIR "$PROGRAMFILES64\NetZapret"
  ReadEnvStr $0 "USERDOMAIN"
  ReadEnvStr $1 "USERNAME"
  StrCpy $InstallAccount "$0\$1"
FunctionEnd

Function ProtectDirectory
  Exch $0
  CreateDirectory "$0"
  ClearErrors
  ExecWait '"$SYSDIR\icacls.exe" "$0" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "$InstallAccount:(OI)(CI)RX"' $1
  ${If} ${Errors}
  ${OrIf} $1 != 0
    MessageBox MB_ICONSTOP "Could not set access rights on $0." /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  Pop $0
FunctionEnd

Section
  SetOutPath "$INSTDIR"
  ${If} ${FileExists} "$INSTDIR\UninstallNetZapret.exe"
    ClearErrors
    ExecWait '"$INSTDIR\NetZapret.exe" --quit' $0
    ${If} ${Errors}
    ${OrIf} $0 != 0
      MessageBox MB_ICONSTOP "Close NetZapret before updating." /SD IDOK
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${ElseIf} ${FileExists} "$INSTDIR\NetZapret.exe"
    MessageBox MB_ICONSTOP "An existing NetZapret installation already uses this folder." /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  Push "$INSTDIR\config"
  Call ProtectDirectory
  Push "$INSTDIR\runtime"
  Call ProtectDirectory
  SetOverwrite on
  ClearErrors
  File "${PAYLOAD}/NetZapret.exe"
  File "${PAYLOAD}/msquic.dll"
  File "${PAYLOAD}/BUILD"
  File "${PAYLOAD}/START.md"
  File "${PAYLOAD}/THIRD-PARTY.md"
  File "${PAYLOAD}/LICENSE*"
  File /r /x "*.pdb" "${PAYLOAD}/desktop"
  File /r "${PAYLOAD}/Assets"
  File /r "${PAYLOAD}/engines"
  File /r "${PAYLOAD}/presets"
  File /r "${PAYLOAD}/themes"
  File /r /x "netzapret.json" /x "rules.user.yaml" "${PAYLOAD}/config"
  ${If} ${Errors}
    MessageBox MB_ICONSTOP "NetZapret files could not be installed. Close any running windows and retry." /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  SetOutPath "$INSTDIR"
  CreateDirectory "$SMPROGRAMS\NetZapret"
  CreateShortCut "$SMPROGRAMS\NetZapret\NetZapret.lnk" "$INSTDIR\desktop\NetZapret.Desktop.exe"
  CreateShortCut "$SMPROGRAMS\NetZapret\NetZapret Classic.lnk" "$INSTDIR\NetZapret.exe"
  WriteUninstaller "$INSTDIR\UninstallNetZapret.exe"
  WriteRegStr HKLM "${PRODUCT_KEY}" "DisplayName" "NetZapret"
  WriteRegStr HKLM "${PRODUCT_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${PRODUCT_KEY}" "Publisher" "HikariRisser"
  WriteRegStr HKLM "${PRODUCT_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${PRODUCT_KEY}" "DisplayIcon" "$INSTDIR\NetZapret.exe"
  WriteRegStr HKLM "${PRODUCT_KEY}" "UninstallString" '"$INSTDIR\UninstallNetZapret.exe"'
  WriteRegDWORD HKLM "${PRODUCT_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${PRODUCT_KEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetRegView 64
  SetShellVarContext all
  SetOutPath "$INSTDIR"
  ${If} ${FileExists} "$INSTDIR\NetZapret.exe"
    ClearErrors
    ExecWait '"$INSTDIR\NetZapret.exe" --quit' $0
    ${If} ${Errors}
    ${OrIf} $0 != 0
      MessageBox MB_ICONSTOP "Close NetZapret before removing it." /SD IDOK
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${EndIf}
  SetOutPath "$TEMP"
  Delete "$SMPROGRAMS\NetZapret\NetZapret.lnk"
  Delete "$SMPROGRAMS\NetZapret\NetZapret Classic.lnk"
  RMDir "$SMPROGRAMS\NetZapret"
  RMDir /r /REBOOTOK "$INSTDIR\desktop"
  RMDir /r /REBOOTOK "$INSTDIR\Assets"
  RMDir /r /REBOOTOK "$INSTDIR\engines"
  RMDir /r /REBOOTOK "$INSTDIR\presets"
  RMDir /r /REBOOTOK "$INSTDIR\themes"
  Delete /REBOOTOK "$INSTDIR\NetZapret.exe"
  Delete /REBOOTOK "$INSTDIR\msquic.dll"
  Delete "$INSTDIR\BUILD"
  Delete "$INSTDIR\START.md"
  Delete "$INSTDIR\THIRD-PARTY.md"
  Delete "$INSTDIR\LICENSE*"
  Delete "$INSTDIR\UninstallNetZapret.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKLM "${PRODUCT_KEY}"
SectionEnd
