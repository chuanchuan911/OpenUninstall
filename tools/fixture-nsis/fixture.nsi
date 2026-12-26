Unicode True
!ifndef RUN_ID
  !error "RUN_ID is required (run tools/test-e2e.mjs)"
!endif
!define APP_NAME "OpenUninstall V2 Fixture ${RUN_ID}"
Name "${APP_NAME}"
OutFile "..\..\out\fixture-${RUN_ID}-setup.exe"
InstallDir "$LOCALAPPDATA\OpenUninstall\sandbox\e2e-${RUN_ID}\FixtureApp"
RequestExecutionLevel user
SilentInstall silent
SilentUninstall silent

!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\OpenUninstallV2Fixture${RUN_ID}"
!define RESIDUE_REG "Software\${APP_NAME}"

Section "Install"
  SetOutPath "$INSTDIR"
  FileOpen $0 "$INSTDIR\app.txt" w
  FileWrite $0 "OpenUninstall V2 E2E Fixture Payload"
  FileClose $0

  ; Intentional leftover residue in LocalAppData (outside InstallDir)
  CreateDirectory "$LOCALAPPDATA\${APP_NAME}\缓存目录"
  FileOpen $0 "$LOCALAPPDATA\${APP_NAME}\缓存目录\用户数据.dat" w
  FileWrite $0 "residue-payload-utf8-验证数据-2026"
  FileClose $0

  ; Intentional leftover registry key (multiple value types)
  WriteRegStr HKCU "${RESIDUE_REG}" "StringVal" "测试值-OpenUninstall"
  WriteRegDWORD HKCU "${RESIDUE_REG}" "DwordVal" 305419896
  WriteRegBin HKCU "${RESIDUE_REG}" "BinaryVal" DEADBEEF01020304

  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ; Standard HKCU Uninstall registration
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "OpenUninstall QA"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "2.0.1"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallDate" "20261213"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" 2048
SectionEnd

Section "Uninstall"
  ; Explicit test-only cancellation. Return a nominal success code but keep
  ; the app and registration so the caller has to verify the actual state.
  IfFileExists "$INSTDIR\simulate-cancel" 0 performUninstall
  FileOpen $0 "$INSTDIR\cancel-observed" w
  FileWrite $0 "cancelled"
  FileClose $0
  SetErrorLevel 0
  Quit
  performUninstall:
  ; Negative control. Only remove the registration. The caller must notice.
  IfFileExists "$INSTDIR\simulate-retained" 0 removeFiles
  DeleteRegKey HKCU "${UNINST_KEY}"
  SetErrorLevel 0
  Quit
  removeFiles:
  Delete "$INSTDIR\app.txt"
  ClearErrors
  Delete "$INSTDIR\Uninstall.exe"
  IfErrors 0 +2
    WriteRegDWORD HKCU "${RESIDUE_REG}" "DeleteFailed" 1
  RMDir "$INSTDIR"
  DeleteRegKey HKCU "${UNINST_KEY}"
  Sleep 300
  WriteRegDWORD HKCU "${RESIDUE_REG}" "ChildFinished" 1
  ; Deliberately DO NOT delete $LOCALAPPDATA\OpenUninstall V2 Fixture or HKCU\${RESIDUE_REG}
  ; so BCUninstaller JunkManager + OpenUninstall RollbackTrashService are verified end-to-end!
SectionEnd
