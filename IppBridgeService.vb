Imports System.Diagnostics
Imports System.IO
Imports System.ServiceProcess

Namespace IppServer

    Public Class IppBridgeService
        Inherits ServiceBase

        Public Const DefaultServiceName As String = "IppBridgePrinter"
        Public Const DefaultDisplayName As String = "IPP Bridge Printer"
        Public Const DefaultDescription As String = "Bridges IPP/mDNS/WSD network print jobs to a Windows printer."

        Private ReadOnly _iniPath As String

        Public Sub New(iniPath As String)

            ServiceName = DefaultServiceName
            CanStop = True
            CanShutdown = True
            CanPauseAndContinue = False
            AutoLog = False
            _iniPath = iniPath

        End Sub

        Protected Overrides Sub OnStart(args() As String)

            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory)

            Dim effectiveIni As String = _iniPath

            If args IsNot Nothing AndAlso args.Length > 0 AndAlso Not String.IsNullOrWhiteSpace(args(0)) Then
                effectiveIni = args(0)
            End If

            If Not Program.StartServerCore(effectiveIni, True) Then
                Throw New InvalidOperationException("Failed to start IPP Bridge Printer service. Check ippserver.log for details.")
            End If

        End Sub

        Protected Overrides Sub OnStop()
            Program.ShutdownServer("Windows Service stop")
        End Sub

        Protected Overrides Sub OnShutdown()
            Program.ShutdownServer("Windows system shutdown")
        End Sub

        Public Shared Function InstallService(iniPath As String) As Integer

            Dim exePath As String = Process.GetCurrentProcess().MainModule.FileName
            Dim fullIni As String = Path.GetFullPath(iniPath)
            Dim defaultIni As String = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ippserver.ini"))

            Dim binPath As String = String.Format("""{0}"" --service", exePath)

            If Not String.Equals(fullIni, defaultIni, StringComparison.OrdinalIgnoreCase) Then
                binPath = String.Format("""{0}"" --service ""{1}""", exePath, fullIni)
            End If

            ' Format required by sc.exe: space after '=' and escaped quotes inside binPath=
            Dim createArgs As String = String.Format("create {0} binPath= ""{1}"" start= auto DisplayName= ""{2}""",
                                                     DefaultServiceName,
                                                     binPath.Replace("""", "\"""),
                                                     DefaultDisplayName)

            Dim rc As Integer = RunSc(createArgs)

            If rc <> 0 Then
                Console.WriteLine("Service registration failed (exit code " & rc.ToString() & "). Run this command from an Administrator Command Prompt.")
                Return rc
            End If

            RunSc(String.Format("description {0} ""{1}""", DefaultServiceName, DefaultDescription))
            Console.WriteLine("Windows Service '" & DefaultServiceName & "' installed successfully (Startup Type: Automatic).")
            Console.WriteLine("Start it with: sc start " & DefaultServiceName)

            Return 0

        End Function

        Public Shared Function UninstallService() As Integer

            Console.WriteLine("Stopping Windows Service '" & DefaultServiceName & "' (if running)...")
            RunSc("stop " & DefaultServiceName)

            Dim rc As Integer = RunSc("delete " & DefaultServiceName)

            If rc <> 0 Then
                Console.WriteLine("Service removal failed (exit code " & rc.ToString() & "). Run this command from an Administrator Command Prompt.")
                Return rc
            End If

            Console.WriteLine("Windows Service '" & DefaultServiceName & "' removed.")

            Return 0

        End Function

        Private Shared Function RunSc(arguments As String) As Integer

            Dim psi As New ProcessStartInfo("sc.exe", arguments)

            psi.UseShellExecute = False
            psi.RedirectStandardOutput = True
            psi.RedirectStandardError = True
            psi.CreateNoWindow = True

            Using proc As Process = Process.Start(psi)

                Dim stdout As String = proc.StandardOutput.ReadToEnd()
                Dim stderr As String = proc.StandardError.ReadToEnd()

                proc.WaitForExit()

                If Not String.IsNullOrWhiteSpace(stdout) Then
                    Console.WriteLine(stdout.Trim())
                End If

                If Not String.IsNullOrWhiteSpace(stderr) Then
                    Console.WriteLine(stderr.Trim())
                End If

                Return proc.ExitCode

            End Using

        End Function

    End Class

End Namespace
