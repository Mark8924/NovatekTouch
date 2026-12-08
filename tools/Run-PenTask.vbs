Option Explicit
Dim shell, args, command, i
Set shell = CreateObject("WScript.Shell")
Set args = WScript.Arguments
If args.Count < 1 Then WScript.Quit 2
command = """" & shell.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File"
For i = 0 To args.Count - 1
    If InStr(args(i), """") > 0 Then WScript.Quit 2
    command = command & " """ & args(i) & """"
Next
' Hide the console at creation and keep the scheduled task tracking the worker.
WScript.Quit shell.Run(command, 0, True)
