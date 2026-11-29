package main

import (
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

var sessionID = regexp.MustCompile(`^[0-9a-f]{32}$`)
var userName = regexp.MustCompile(`^[\p{L}\p{N}](?:[\p{L}\p{N}_.-]| [\p{L}\p{N}_.-]){0,19}$`)

func main() {
	os.Exit(run())
}

func run() int {
	if len(os.Args) != 3 || !userName.MatchString(os.Args[1]) || !sessionID.MatchString(os.Args[2]) {
		return 1
	}
	exe, err := os.Executable()
	if err != nil {
		return 1
	}
	folder := filepath.Dir(exe)
	setup := filepath.Dir(folder)
	local := filepath.Dir(setup)
	if !strings.EqualFold(filepath.Base(folder), "clipboard-sync") || !strings.EqualFold(filepath.Base(setup), "ClaudeEnvironmentSetup") {
		return 1
	}
	job, err := windows.CreateJobObject(nil, nil)
	if err != nil {
		return 1
	}
	defer windows.CloseHandle(job)
	limits := windows.JOBOBJECT_EXTENDED_LIMIT_INFORMATION{}
	limits.BasicLimitInformation.LimitFlags = windows.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
	_, err = windows.SetInformationJobObject(job, windows.JobObjectExtendedLimitInformation,
		uintptr(unsafe.Pointer(&limits)), uint32(unsafe.Sizeof(limits)))
	if err != nil {
		return 1
	}
	child := exec.Command(filepath.Join(setup, "pwsh", "pwsh.exe"),
		"-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-File", filepath.Join(folder, "ClipboardSyncAgent.ps1"),
		"-UserName", os.Args[1], "-SessionId", os.Args[2], "-LocalAppData", local, "-Interactive")
	child.Dir = folder
	child.SysProcAttr = &syscall.SysProcAttr{CreationFlags: windows.CREATE_NO_WINDOW}
	if err = child.Start(); err != nil {
		return 1
	}
	handle, err := windows.OpenProcess(windows.PROCESS_SET_QUOTA|windows.PROCESS_TERMINATE, false, uint32(child.Process.Pid))
	if err == nil {
		err = windows.AssignProcessToJobObject(job, handle)
		windows.CloseHandle(handle)
	}
	if err != nil {
		child.Process.Kill()
		child.Wait()
		return 1
	}
	if err = child.Wait(); err != nil {
		return 1
	}
	return 0
}
