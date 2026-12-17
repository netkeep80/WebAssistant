Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "metadata.nsh"

!if ${NSIS_PTR_SIZE} != 4
  !error "A2a requires x86 NSIS stub."
!endif
OutFile "${WA_ARTIFACT}"
InstallDir "$PROGRAMFILES64\WebAssistant"
RequestExecutionLevel admin
CRCCheck force
SetCompressor /SOLID lzma
AllowSkipFiles off
VIProductVersion "${WA_VERSION}.0"

!define MUI_ICON "branding\webassistant-icon.ico"
!define MUI_UNICON "branding\webassistant-icon.ico"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "Russian"
!include "metadata-version.nsh"
VIAddVersionKey /LANG=1049 "FileVersion" "${WA_VERSION}"
VIAddVersionKey /LANG=1049 "ProductVersion" "${WA_VERSION}"
!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\WebAssistant.NSIS"
Var FailureReason
Var ProductDisplayName
Var RemovalName
Var RemovalRequired

; Не обходить reparse point. Отсутствие каталога допустимо при повторе.
!macro CheckPath PATH KIND
  System::Call 'kernel32::GetFileAttributesW(w "${PATH}") i .r0 ?e'
  Pop $1
  ${If} $0 == -1
    ${If} $1 != 2
    ${AndIf} $1 != 3
      StrCpy $FailureReason "Не удалось проверить путь ${PATH}: Win32 $1."
      Goto failed
    ${EndIf}
  ${Else}
    IntOp $2 $0 & 0x410
    ; IntOp returns decimal text; compare the mask numerically, not as a string.
    ${If} $2 <> ${KIND}
      StrCpy $FailureReason "Недопустимый тип пути ${PATH}: атрибуты $0."
      Goto failed
    ${EndIf}
  ${EndIf}
!macroend

!macro CheckDirectory PATH
  !insertmacro CheckPath "${PATH}" 0x10
!macroend

!macro CheckFile PATH
  !insertmacro CheckPath "${PATH}" 0
!macroend

!macro RemoveKnownFile PATH
  !insertmacro CheckFile "${PATH}"
  ${If} $0 != -1
    ClearErrors
    Delete "${PATH}"
    IfErrors failed
  ${EndIf}
!macroend

!macro RemoveDirectory PATH
  !insertmacro CheckDirectory "${PATH}"
  ${If} $0 != -1
    ClearErrors
    RMDir "${PATH}"
    IfErrors failed
  ${EndIf}
!macroend

; Атомарное создание с DACL: существующий объект не принимается.
; SECURITY_ATTRIBUTES x86: 12 байт. D:P исключает наследование лишних прав.
!macro CreateProtectedDirectory PATH SDDL
  System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w "${SDDL}", i 1, *p .r1, p 0) i .r0'
  ${If} $0 == 0
    Goto failed
  ${EndIf}
  System::Call '*(i 12, p r1, i 0) p .r2'
  ${If} $2 == 0
    System::Call 'kernel32::LocalFree(p r1) p'
    Goto failed
  ${EndIf}
  System::Call 'kernel32::CreateDirectoryW(w "${PATH}", p r2) i .r0'
  System::Free $2
  System::Call 'kernel32::LocalFree(p r1) p'
  ${If} $0 == 0
    Goto failed
  ${EndIf}
!macroend

!macro EnsureStateDirectory PATH
  !insertmacro CheckDirectory "${PATH}"
  ${If} $0 == -1
    !insertmacro CreateProtectedDirectory "${PATH}" "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
  ${EndIf}
!macroend

!macro CheckStatePaths
  !insertmacro CheckDirectory "$APPDATA\WebAssistant"
  !insertmacro CheckDirectory "$APPDATA\WebAssistant\config"
  !insertmacro CheckDirectory "$APPDATA\WebAssistant\logs"
  !insertmacro CheckDirectory "$APPDATA\WebAssistant\data"
  !insertmacro CheckFile "$APPDATA\WebAssistant\config\appsettings.json"
  !insertmacro CheckFile "$APPDATA\WebAssistant\config\appsettings.example.json"
!macroend

!macro CheckFreeInstallation
  StrCpy $RemovalRequired 0
  StrCpy $RemovalName $ProductDisplayName
  !insertmacro CheckDirectory "$INSTDIR"
  ; Даже неполная существующая NSIS registration не принадлежит новой установке.
  System::Call 'advapi32::RegOpenKeyExW(p 0x80000002, w "${ARP}", i 0, i 0x20119, *p .r1) i .r0'
  ${If} $0 == 0
    System::Call 'advapi32::RegCloseKey(p r1) i'
    ; Используем отображаемое имя именно установленного продукта, если оно известно.
    ClearErrors
    ReadRegStr $0 HKLM "${ARP}" "DisplayName"
    ${If} $0 != ""
      StrCpy $RemovalName $0
    ${EndIf}
    StrCpy $RemovalRequired 1
    StrCpy $FailureReason "Найдена зарегистрированная установка NSIS."
    Goto failed
  ${EndIf}
  ${If} $0 != 2
  ${AndIf} $0 != 3
    StrCpy $FailureReason "Ошибка проверки регистрации NSIS: Win32 $0."
    Goto failed
  ${EndIf}
  ClearErrors
  ExecWait '"$SYSDIR\sc.exe" query WebAssistant' $0
  ${If} ${Errors}
    StrCpy $FailureReason "Не удалось запустить проверку службы WebAssistant."
    Goto failed
  ${EndIf}
  ${If} $0 == 0
    StrCpy $RemovalRequired 1
    StrCpy $FailureReason "Найдена прежняя служба приложения: SCM 0."
    Goto failed
  ${ElseIf} $0 == 1072
    StrCpy $FailureReason "Удаление прежней версии ещё не завершено. Закройте окно служб, при необходимости перезагрузите Windows и повторите установку. (SCM 1072)"
    Goto failed
  ${ElseIf} $0 != 1060
    StrCpy $FailureReason "Не удалось проверить службу приложения. Обратитесь к администратору. (SCM $0)"
    Goto failed
  ${EndIf}
!macroend

; Existing preflight, explicit NSIS-only mode, extracted to a newly protected directory.
; Never execute anything from the former installation tree.
!macro PrepareResidualRoot
  !insertmacro CheckDirectory "$PROGRAMFILES64"
  ClearErrors
  GetTempFileName $R6 "$PROGRAMFILES64"
  IfErrors failed
  ClearErrors
  Delete "$R6"
  IfErrors failed
  !insertmacro CreateProtectedDirectory "$R6" "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)"
  ClearErrors
  SetOutPath "$R6"
  File /oname=WebAssistant.UpgradePreflight.exe "app\WebAssistant.UpgradePreflight.exe"
  IfErrors prepare_cleanup_failed
  ClearErrors
  ExecWait '"$R6\WebAssistant.UpgradePreflight.exe" --prepare-nsis-install' $R7
  IfErrors prepare_cleanup_failed
  StrCmp $R7 0 prepare_cleanup prepare_cleanup_failed
prepare_cleanup_failed:
  StrCpy $R7 1
prepare_cleanup:
  SetOutPath "$SYSDIR"
  !insertmacro RemoveKnownFile "$R6\WebAssistant.UpgradePreflight.exe"
  !insertmacro RemoveDirectory "$R6"
  ${If} $R7 != 0
    StrCpy $FailureReason "Не пройдена проверка прежней установки. См. WebAssistant-UpgradePreflight.log в TEMP."
    Goto failed
  ${EndIf}
!macroend

; Только предложение открыть штатный интерфейс Windows. Не исполняем
; UninstallString из реестра, не меняем SCM и не продолжаем установку.
Function ShowRemovalRequired
  IfSilent done
  MessageBox MB_YESNO|MB_ICONINFORMATION|MB_DEFBUTTON1 "Перед установкой новой версии необходимо удалить ранее установленное приложение «$RemovalName».$\r$\n$\r$\nОткройте «Программы и компоненты», выберите приложение и нажмите «Удалить». После завершения удаления снова запустите этот установщик.$\r$\n$\r$\nОткрыть список установленных программ сейчас?" /SD IDNO IDNO done
  ; Явное согласие пользователя: передаём право активации только Windows Shell,
  ; который может открыть окно в уже работающем процессе Explorer.
  System::Call 'user32::GetShellWindow() p .r0'
  ${If} $0 != 0
    StrCpy $1 0
    System::Call 'user32::GetWindowThreadProcessId(p r0, *i .r1) i'
    ${If} $1 != 0
      System::Call 'user32::AllowSetForegroundWindow(i r1) i'
    ${EndIf}
  ${EndIf}
  ClearErrors
  ExecShell "open" "$SYSDIR\control.exe" "/name Microsoft.ProgramsAndFeatures" SW_SHOWNORMAL
  IfErrors 0 done
  MessageBox MB_OK|MB_ICONINFORMATION "Не удалось открыть список программ. Нажмите Win+R, введите appwiz.cpl и удалите прежнюю версию приложения «$RemovalName»." /SD IDOK
done:
FunctionEnd

Function .onInit
  StrCpy $RemovalRequired 0
  !include "metadata-runtime.nsh"
  StrCpy $ProductDisplayName $R3
  StrCpy $FailureReason "Требуется Windows x64."
  ${IfNot} ${RunningX64}
    Goto failed
  ${EndIf}
  SetRegView 64
  SetShellVarContext all
  ; Игнорируем /D: технический каталог не настраивается.
  StrCpy $INSTDIR "$PROGRAMFILES64\WebAssistant"
  !insertmacro CheckFreeInstallation
  !insertmacro CheckStatePaths
  Return
failed:
  SetErrorLevel 1
  ${If} $RemovalRequired == 1
    Call ShowRemovalRequired
  ${Else}
    MessageBox MB_OK|MB_ICONSTOP "Установка не может начаться.$\r$\n$FailureReason" /SD IDOK
  ${EndIf}
  Abort
FunctionEnd

Section "WebAssistant"
  StrCpy $FailureReason "Ошибка операции установки. Сохранённые данные не удаляются."
  ; Повторяем проверку после UI и до изменения файлов.
  !insertmacro CheckFreeInstallation
  !insertmacro CheckStatePaths
  !insertmacro PrepareResidualRoot
  ; После подготовки каталог должен быть свободен; CreateProtectedDirectory не принимает существующий объект.
  !insertmacro CheckFreeInstallation
  ; Существующие каталоги состояния и ACL не изменяем автоматически.
  !insertmacro EnsureStateDirectory "$APPDATA\WebAssistant"
  !insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\config"
  !insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\logs"
  !insertmacro EnsureStateDirectory "$APPDATA\WebAssistant\data"
  !insertmacro CreateProtectedDirectory "$INSTDIR" "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)"
  ClearErrors
  SetOutPath "$INSTDIR"
  File /r "app\*"
  IfErrors failed
  !insertmacro CheckFile "$APPDATA\WebAssistant\config\appsettings.json"
  ClearErrors
  SetOutPath "$APPDATA\WebAssistant\config"
  SetOverwrite off
  File "config\appsettings.json"
  IfErrors failed
  SetOverwrite on
  ; Заменяем только installer-owned example. Не пишем через существующую ссылку.
  !insertmacro RemoveKnownFile "$APPDATA\WebAssistant\config\appsettings.example.json"
  ClearErrors
  File "config\appsettings.example.json"
  IfErrors failed
  ClearErrors
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\uninstall.exe"
  IfErrors failed

  !include "metadata-runtime.nsh"
  ClearErrors
  WriteRegStr HKLM "${ARP}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${ARP}" "DisplayName" "$R3"
  WriteRegStr HKLM "${ARP}" "DisplayVersion" "${WA_VERSION}"
  WriteRegStr HKLM "${ARP}" "Publisher" "$R5"
  WriteRegStr HKLM "${ARP}" "DisplayIcon" "$INSTDIR\WebAssistant.exe"
  WriteRegStr HKLM "${ARP}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKLM "${ARP}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKLM "${ARP}" "NoModify" 1
  WriteRegDWORD HKLM "${ARP}" "NoRepair" 1
  IfErrors failed

  ClearErrors
  ExecWait '"$SYSDIR\sc.exe" create WebAssistant binPath= "\"$INSTDIR\WebAssistant.exe\"" start= auto DisplayName= $R1' $0
  IfErrors failed
  ${If} $0 != 0
    Goto failed
  ${EndIf}
  ; Проверяем точное quoting до запуска привилегированного процесса.
  ClearErrors
  ReadRegStr $0 HKLM "SYSTEM\CurrentControlSet\Services\WebAssistant" "ImagePath"
  IfErrors failed
  ${If} $0 != '"$INSTDIR\WebAssistant.exe"'
    Goto failed
  ${EndIf}
  ClearErrors
  ExecWait '"$SYSDIR\sc.exe" description WebAssistant $R2' $0
  IfErrors failed
  ${If} $0 != 0
    Goto failed
  ${EndIf}
  ; Проверяем точность metadata SCM до запуска службы, без нормализации/обрезки.
  ClearErrors
  ReadRegStr $0 HKLM "SYSTEM\CurrentControlSet\Services\WebAssistant" "DisplayName"
  IfErrors failed
  StrCmpS $0 $R3 +2
  Goto failed
  ClearErrors
  ReadRegStr $0 HKLM "SYSTEM\CurrentControlSet\Services\WebAssistant" "Description"
  IfErrors failed
  StrCmpS $0 $R4 +2
  Goto failed
  ClearErrors
  ExecWait '"$SYSDIR\net.exe" start WebAssistant' $0
  IfErrors failed
  ${If} $0 != 0
    Goto failed
  ${EndIf}
  SetErrorLevel 0
  Goto done
failed:
  DetailPrint "Установка не завершена. Сохранённые остатки не удаляются. Автоматический rollback не реализован."
  SetErrorLevel 1
  ${If} $RemovalRequired == 1
    Call ShowRemovalRequired
  ${Else}
    MessageBox MB_OK|MB_ICONSTOP "Ошибка установки.$\r$\n$FailureReason" /SD IDOK
  ${EndIf}
  Abort
done:
SectionEnd

Function un.onInit
  ${IfNot} ${RunningX64}
    Goto failed
  ${EndIf}
  SetRegView 64
  SetShellVarContext all
  ${If} $INSTDIR != "$PROGRAMFILES64\WebAssistant"
    Goto failed
  ${EndIf}
  !insertmacro CheckDirectory "$INSTDIR"
  ClearErrors
  ReadRegStr $0 HKLM "${ARP}" "InstallLocation"
  IfErrors failed
  ${If} $0 != "$INSTDIR"
    Goto failed
  ${EndIf}
  ClearErrors
  ReadRegStr $0 HKLM "${ARP}" "DisplayVersion"
  IfErrors failed
  ${If} $0 != "${WA_VERSION}"
    Goto failed
  ${EndIf}
  Return
failed:
  SetErrorLevel 1
  MessageBox MB_OK|MB_ICONSTOP "Не подтверждена идентичность установки NSIS." /SD IDOK
  Abort
FunctionEnd

Section "Uninstall"
  !insertmacro CheckDirectory "$INSTDIR"
  !include "check-dirs.nsh"
  !insertmacro CheckDirectory "$APPDATA\WebAssistant"
  !insertmacro CheckDirectory "$APPDATA\WebAssistant\config"
  !insertmacro CheckFile "$APPDATA\WebAssistant\config\appsettings.json"
  !insertmacro CheckFile "$INSTDIR\WebAssistant.UpgradePreflight.exe"
  SetOutPath "$INSTDIR"
  ClearErrors
  ExecWait '"$SYSDIR\sc.exe" query WebAssistant' $0
  IfErrors failed
  ${If} $0 == 0
    ClearErrors
    ReadRegStr $0 HKLM "SYSTEM\CurrentControlSet\Services\WebAssistant" "ImagePath"
    IfErrors failed
    ${If} $0 != '"$INSTDIR\WebAssistant.exe"'
      Goto failed
    ${EndIf}
    ; Штатная остановка service/worker из действующей реализации.
    ClearErrors
    ExecWait '"$INSTDIR\WebAssistant.UpgradePreflight.exe"' $0
    IfErrors failed
    ${If} $0 != 0
      Goto failed
    ${EndIf}
    ClearErrors
    ExecWait '"$SYSDIR\sc.exe" delete WebAssistant' $0
    IfErrors failed
    ${If} $0 != 0
      Goto failed
    ${EndIf}
    StrCpy $R0 30
wait_service:
    ClearErrors
    ExecWait '"$SYSDIR\sc.exe" query WebAssistant' $0
    IfErrors failed
    ${If} $0 == 1060
      Goto remove_payload
    ${EndIf}
    ${If} $0 != 0
    ${AndIf} $0 != 1072
      Goto failed
    ${EndIf}
    IntOp $R0 $R0 - 1
    ${If} $R0 == 0
      Goto failed
    ${EndIf}
    Sleep 1000
    Goto wait_service
  ${ElseIf} $0 != 1060
    Goto failed
  ${EndIf}

remove_payload:
  SetOutPath "$SYSDIR"
  !include "remove-files.nsh"
  !include "remove-dirs.nsh"
  ; Не удаляем чужие файлы, оставляем uninstaller при неизвестном остатке.
  ClearErrors
  FindFirst $0 $1 "$INSTDIR\*"
  IfErrors failed
scan_root:
  ${If} $1 != "."
  ${AndIf} $1 != ".."
  ${AndIf} $1 != "uninstall.exe"
    FindClose $0
    Goto failed
  ${EndIf}
  ClearErrors
  FindNext $0 $1
  IfErrors root_clear
  Goto scan_root
root_clear:
  FindClose $0
  ClearErrors
  Delete "$INSTDIR\uninstall.exe"
  IfErrors failed
  ClearErrors
  RMDir "$INSTDIR"
  IfErrors failed
  ClearErrors
  DeleteRegKey HKLM "${ARP}"
  IfErrors failed
  ; ProgramData/config, logs и data не удаляются.
  SetErrorLevel 0
  Goto done
failed:
  SetErrorLevel 1
  MessageBox MB_OK|MB_ICONSTOP "Удаление не завершено. Конфигурация и данные сохранены. Проверьте службу и файлы." /SD IDOK
  Abort
done:
SectionEnd
