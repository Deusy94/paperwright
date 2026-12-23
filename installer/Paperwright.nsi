; Installs for the current user, so Windows asks for no administrator rights.
; Build: dotnet publish (see README), then: makensis -DVERSION=0.3.0 installer/Paperwright.nsi
Unicode true
!include "MUI2.nsh"

!ifndef VERSION
  !error "Pass the version, for example -DVERSION=0.3.0"
!endif
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Paperwright"
!define CLASSES "Software\Classes"

Name "Paperwright"
OutFile "..\dist\Paperwright-${VERSION}-setup.exe"
InstallDir "$LOCALAPPDATA\Programs\Paperwright"
InstallDirRegKey HKCU "${KEY}" "InstallLocation"
RequestExecutionLevel user
SetCompress off ; The app is already compressed.
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "Paperwright"
VIAddVersionKey "FileDescription" "Paperwright setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "MIT licence"

!define MUI_ICON "..\src\Paperwright.App\Assets\app.ico"
!define MUI_UNICON "..\src\Paperwright.App\Assets\app.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\Paperwright.exe"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Section
  SetOutPath "$INSTDIR"
  File "..\dist\Paperwright.exe"
  File "..\LICENSE"
  File "..\THIRD-PARTY-NOTICES.md"
  File "..\THIRD-PARTY-LICENSES.txt"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\Paperwright.lnk" "$INSTDIR\Paperwright.exe"

  ; Offer the app under "Open with" for PDFs. The user's default PDF program does not change.
  WriteRegStr HKCU "${CLASSES}\Paperwright.pdf" "" "PDF document"
  WriteRegStr HKCU "${CLASSES}\Paperwright.pdf\shell\open\command" "" '"$INSTDIR\Paperwright.exe" "%1"'
  WriteRegStr HKCU "${CLASSES}\.pdf\OpenWithProgids" "Paperwright.pdf" ""
  WriteRegStr HKCU "${CLASSES}\Applications\Paperwright.exe" "FriendlyAppName" "Paperwright"
  WriteRegStr HKCU "${CLASSES}\Applications\Paperwright.exe\shell\open\command" "" '"$INSTDIR\Paperwright.exe" "%1"'
  WriteRegStr HKCU "${CLASSES}\Applications\Paperwright.exe\SupportedTypes" ".pdf" ""
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'

  WriteRegStr HKCU "${KEY}" "DisplayName" "Paperwright"
  WriteRegStr HKCU "${KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\Paperwright.exe"
  WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
SectionEnd

; The image library in %APPDATA%\Paperwright is the user's own data, so it stays.
Section "Uninstall"
  Delete "$INSTDIR\Paperwright.exe"
  Delete "$INSTDIR\LICENSE"
  Delete "$INSTDIR\THIRD-PARTY-NOTICES.md"
  Delete "$INSTDIR\THIRD-PARTY-LICENSES.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$SMPROGRAMS\Paperwright.lnk"
  DeleteRegKey HKCU "${CLASSES}\Paperwright.pdf"
  DeleteRegValue HKCU "${CLASSES}\.pdf\OpenWithProgids" "Paperwright.pdf"
  DeleteRegKey HKCU "${CLASSES}\Applications\Paperwright.exe"
  DeleteRegKey HKCU "${KEY}"
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
SectionEnd
