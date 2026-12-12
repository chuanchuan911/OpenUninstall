Unicode True
Name "OpenUninstall V2 Fixture"
OutFile "..\..\out\fixture-v2-setup.exe"
InstallDir "$LOCALAPPDATA\OpenUninstall\sandbox\e2e-v2\FixtureApp"
RequestExecutionLevel user
SilentInstall silent
SilentUninstall silent

!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenUninstallV2Fixture"
!define RESIDUE_REG "Software\OpenUninstall V2 Fixture"

Section "Install"
  SetOutPath "$INSTDIR"
  FileOpen $0 "$INSTDIR\app.txt" w
  FileWrite $0 "OpenUninstall V2 E2E Fixture Payload"
  FileClose $0

  ; Intentional leftover residue in LocalAppData (outside InstallDir)
  CreateDirectory "$LOCALAPPDATA\OpenUninstall V2 Fixture\缓存目录"
  FileOpen $0 "$LOCALAPPDATA\OpenUninstall V2 Fixture\缓存目录\用户数据.dat" w
  FileWrite $0 "residue-payload-utf8-验证数据-2026"
  FileClose $0

  ; Intentional leftover registry key (multiple value types)
  WriteRegStr HKCU "${RESIDUE_REG}" "StringVal" "测试值-OpenUninstall"
  WriteRegDWORD HKCU "${RESIDUE_REG}" "DwordVal" 305419896
  WriteRegBin HKCU "${RESIDUE_REG}" "BinaryVal" DEADBEEF01020304

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Standard HKCU Uninstall registration
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "OpenUninstall V2 Fixture"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "OpenUninstall QA"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "2.0.1"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallDate" "20261213"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" 2048
SectionEnd

Section "Uninstall"
  Delete "$INSTDIR\app.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${UNINST_KEY}"
  ; Deliberately DO NOT delete $LOCALAPPDATA\OpenUninstall V2 Fixture or HKCU\${RESIDUE_REG}
  ; so BCUninstaller JunkManager + OpenUninstall RollbackTrashService are verified end-to-end!
SectionEnd
