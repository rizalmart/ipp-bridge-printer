Imports System.Diagnostics
Imports System.IO
Imports System.Net
Imports System.Net.NetworkInformation
Imports System.Runtime.InteropServices
Imports System.ServiceProcess
Imports System.Threading

Namespace IppServer

    Module Program

        Private Delegate Function ConsoleCtrlDelegate(ctrlType As Integer) As Boolean

        <DllImport("kernel32.dll", SetLastError:=True)>
        Private Function SetConsoleCtrlHandler(handlerRoutine As ConsoleCtrlDelegate, add As Boolean) As Boolean
        End Function

        <DllImport("kernel32.dll")>
        Private Function GetConsoleWindow() As IntPtr
        End Function

        <DllImport("user32.dll")>
        Private Function ShowWindow(hWnd As IntPtr, nCmdShow As Integer) As Boolean
        End Function

        <DllImport("kernel32.dll", SetLastError:=True)>
        Private Function SetProcessWorkingSetSize(hProcess As IntPtr, dwMinimumWorkingSetSize As IntPtr, dwMaximumWorkingSetSize As IntPtr) As Boolean
        End Function

        Private Const SW_HIDE As Integer = 0

        Private Const CTRL_C_EVENT As Integer = 0
        Private Const CTRL_BREAK_EVENT As Integer = 1
        Private Const CTRL_CLOSE_EVENT As Integer = 2
        Private Const CTRL_LOGOFF_EVENT As Integer = 5
        Private Const CTRL_SHUTDOWN_EVENT As Integer = 6

        Private Const DefaultPrinterPollMs As Integer = 3000
        Private Const MemoryTrimIntervalMs As Integer = 60000
        Private Const MemoryTrimCooldownSeconds As Integer = 15

        ' Keep delegate alive as a module field so GC does not collect it while unmanaged kernel32 holds it.
        Private _consoleCtrlHandler As ConsoleCtrlDelegate
        Private ReadOnly _stateLock As New Object()
        Private _settings As ServerSettings
        Private _targetPrinter As String = String.Empty
        Private _sharedPrinters As New List(Of SharedPrinterEntry)()
        Private _defaultAliasPrinter As SharedPrinterEntry
        Private _isMultiPrinter As Boolean = False
        Private _displayNameTemplate As String = String.Empty
        Private _serviceNameTemplate As String = String.Empty
        Private _advertiseIp As IPAddress
        Private _jobManager As JobManager
        Private _httpServer As IppHttpServer
        Private _mdns As MdnsResponder
        Private _wsd As WsdResponder
        Private _defaultPrinterTimer As Timer
        Private _memoryTrimTimer As Timer
        Private _lastTrimTicks As Long = 0
        Private _trimRunning As Integer = 0
        Private _networkHandlerRegistered As Boolean = False
        Private _shutdownStarted As Integer = 0
        Private ReadOnly _exitEvent As New ManualResetEvent(False)

        Sub Main(args() As String)

            Dim baseDir As String = AppDomain.CurrentDomain.BaseDirectory
            Dim iniPath As String = Path.Combine(baseDir, "ippserver.ini")
            Dim modeInstall As Boolean = False
            Dim modeUninstall As Boolean = False
            Dim modeService As Boolean = False
            Dim modeBackground As Boolean = False
            Dim modeConsole As Boolean = False

            If args IsNot Nothing Then
                For Each rawArg As String In args
                    If String.IsNullOrWhiteSpace(rawArg) Then Continue For
                    Dim a As String = rawArg.Trim()
                    Dim lower As String = a.ToLowerInvariant()
                    Select Case lower
                        Case "--install", "/install", "-install"
                            modeInstall = True
                        Case "--uninstall", "/uninstall", "-uninstall"
                            modeUninstall = True
                        Case "--service", "/service", "-service"
                            modeService = True
                        Case "--background", "/background", "-background", "-b"
                            modeBackground = True
                        Case "--console", "/console", "-console", "-c"
                            modeConsole = True
                        Case "--help", "/?", "-h", "/help"
                            PrintUsage()
                            Return
                        Case Else
                            iniPath = a
                    End Select
                Next
            End If

            If modeInstall Then
                Environment.ExitCode = IppBridgeService.InstallService(iniPath)
                Return
            End If

            If modeUninstall Then
                Environment.ExitCode = IppBridgeService.UninstallService()
                Return
            End If

            ' Run as Windows Service when explicitly passed --service or launched non-interactively by SCM.
            If modeService OrElse Not Environment.UserInteractive Then
                ServiceBase.Run(New IppBridgeService(iniPath))
                Return
            End If

            Directory.SetCurrentDirectory(baseDir)

            Dim initialSettings As ServerSettings = IniConfig.LoadOrCreateSettings(iniPath)
            Dim runInBackground As Boolean = (modeBackground OrElse initialSettings.RunInBackground) AndAlso Not modeConsole

            If runInBackground Then
                HideConsoleWindow()
            End If

            If Not StartServerCore(iniPath, runInBackground) Then
                If Not runInBackground Then
                    Console.WriteLine("Press ENTER to exit...")
                    Console.ReadLine()
                End If
                Environment.ExitCode = 1
                Return
            End If

            If runInBackground Then
                ' Wait until Ctrl+C / shutdown / termination signal
                _exitEvent.WaitOne()
                ShutdownServer("background exit")
                Return
            End If

            Console.WriteLine()
            Console.WriteLine("Commands: status | printers | jobs | reload | quit")
            Console.WriteLine()

            While Not _exitEvent.WaitOne(0)

                Dim line As String = Nothing

                Try
                    line = Console.ReadLine()
                Catch
                    Exit While
                End Try

                If line Is Nothing OrElse _exitEvent.WaitOne(0) Then
                    Exit While
                End If

                Dim cmd As String = line.Trim().ToLowerInvariant()

                Select Case cmd
                    Case "quit", "exit", "stop"
                        Exit While
                    Case "printers"
                        PrintInstalledPrinters()
                    Case "status"

                        Dim curSettings As ServerSettings = Nothing
                        Dim curPrinters As New List(Of SharedPrinterEntry)()

                        SyncLock _stateLock
                            curSettings = _settings
                            If _sharedPrinters IsNot Nothing Then
                                curPrinters.AddRange(_sharedPrinters)
                            End If
                        End SyncLock

                        Dim curAlias As SharedPrinterEntry = Nothing
                        Dim curMulti As Boolean = False
                        SyncLock _stateLock
                            curAlias = _defaultAliasPrinter
                            curMulti = _isMultiPrinter
                        End SyncLock

                        Console.WriteLine("Following Default: " & (String.IsNullOrWhiteSpace(curSettings.TargetPrinterName) OrElse curMulti).ToString())
                        Console.WriteLine("PrintMode: " & curSettings.PrintMode)

                        If curMulti AndAlso curAlias IsNot Nothing Then
                            Console.WriteLine("Default Alias (not advertised): " & curAlias.ResourcePath & " -> '" & curAlias.TargetPrinterName & "'")
                        End If

                        For Each sp As SharedPrinterEntry In curPrinters
                            Dim ps As PrinterStatusInfo = WinSpooler.GetPrinterStatus(sp.TargetPrinterName)
                            Console.WriteLine("Printer: " & sp.TargetPrinterName)
                            Console.WriteLine("  Advertised: " & sp.ServiceName)
                            Console.WriteLine("  IPP Path: " & sp.ResourcePath & " | WSD Print Path: " & sp.WsdPrintPath)
                            Console.WriteLine("  Exists: " & ps.Exists.ToString() & " | IPP State: " & ps.IppState.ToString() & " (" & ps.StatusMessage & ") | Queued: " & ps.QueuedJobs.ToString())
                        Next

                    Case "jobs"

                        Dim jobs As List(Of PrintJobRecord) = _jobManager.GetJobs("all", 20)

                        If jobs.Count = 0 Then
                            Console.WriteLine("No jobs recorded.")
                        Else
                            For Each j As PrintJobRecord In jobs
                                Console.WriteLine(String.Format("  IPP #{0} | Win #{1} | {2} | State={3} ({4}) | {5} bytes | '{6}'",
                                                                j.IppJobId, j.WindowsJobId, j.DispatchMode, j.IppState, j.StateReason, j.BytesReceived, j.JobName))
                            Next
                        End If

                    Case "reload"
                        Dim newSettings As ServerSettings = IniConfig.LoadOrCreateSettings(iniPath)

                        Logger.Configure(newSettings.LogLevel, newSettings.LogFile, newSettings.LogToConsole)

                        Dim parsedNames As List(Of String) = ResolveConfiguredPrinters(newSettings.TargetPrinterName)

                        SyncLock _stateLock
                            _displayNameTemplate = newSettings.DisplayName
                            _serviceNameTemplate = newSettings.ServiceName
                            _settings = newSettings
                            ApplyActivePrintersLocked(parsedNames, "Reloaded INI configuration")
                        End SyncLock

                    Case ""
                        ' ignore empty line
                    Case Else
                        Console.WriteLine("Unknown command. Available: status | printers | jobs | reload | quit")
                End Select

            End While

            ShutdownServer("normal exit")

        End Sub

        Friend Function StartServerCore(iniPath As String, runWithoutConsole As Boolean) As Boolean

            Interlocked.Exchange(_shutdownStarted, 0)
            _exitEvent.Reset()

            Dim baseDir As String = AppDomain.CurrentDomain.BaseDirectory
            Dim settings As ServerSettings = IniConfig.LoadOrCreateSettings(iniPath)

            Logger.Configure(settings.LogLevel, settings.LogFile, If(runWithoutConsole, False, settings.LogToConsole))

            Logger.Info("=== IPP Bridge Printer version " & My.Application.Info.Version.ToString & " ===")
            Logger.Info("Configuration file: " & Path.GetFullPath(iniPath))
            Logger.Info("PrintMode: " & settings.PrintMode)

            _displayNameTemplate = settings.DisplayName
            _serviceNameTemplate = settings.ServiceName

            Dim targetNames As List(Of String) = ResolveConfiguredPrinters(settings.TargetPrinterName)
            Dim sharedPrinters As List(Of SharedPrinterEntry) = IniConfig.BuildSharedPrinters(settings, targetNames, _displayNameTemplate, _serviceNameTemplate)
            Dim targetPrinter As String = sharedPrinters(0).TargetPrinterName

            IniConfig.ApplyResolvedNames(settings, targetPrinter)

            Dim anyMissing As Boolean = False

            For Each sp As SharedPrinterEntry In sharedPrinters
                Logger.Info(String.Format("Advertised printer: '{0}' | IPP: {1} | WSD Print: {2} | UUID: {3}",
                                          sp.ServiceName, sp.ResourcePath, sp.WsdPrintPath, sp.Uuid))
                Dim status As PrinterStatusInfo = WinSpooler.GetPrinterStatus(sp.TargetPrinterName)

                If Not status.Exists Then
                    anyMissing = True
                    Logger.Warn("Configured target printer not found or unavailable: '" & sp.TargetPrinterName & "'")
                Else
                    Logger.Info(String.Format("Target Windows Printer: '{0}' | Driver: '{1}' | State: {2}",
                                              sp.TargetPrinterName, status.DriverName, status.StatusMessage))
                End If
            Next

            If anyMissing AndAlso Not runWithoutConsole Then
                PrintInstalledPrinters()
            End If

            Dim isMulti As Boolean = (sharedPrinters.Count > 1)
            Dim defaultAlias As SharedPrinterEntry = Nothing

            If isMulti Then
                Dim curDef As String = WinSpooler.ResolvePrinterName(String.Empty)
                defaultAlias = IniConfig.BuildDefaultAliasPrinter(settings, curDef, _displayNameTemplate, _serviceNameTemplate)
                Logger.Info(String.Format("Multi-printer mode: unadvertised '{0}' redirects to Windows default printer '{1}' (watching every {2}s).",
                                          defaultAlias.ResourcePath, defaultAlias.TargetPrinterName, DefaultPrinterPollMs \ 1000))
            ElseIf String.IsNullOrWhiteSpace(settings.TargetPrinterName) Then
                Logger.Info("TargetPrinterName is blank; watching Windows default printer for changes every " & (DefaultPrinterPollMs \ 1000).ToString() & "s.")
            End If

            Dim pdfTool As String = PrintDispatcher.DetectPdfToolPath(settings.PdfPrintTool)

            If pdfTool.Length > 0 Then
                Logger.Info("PDF helper detected: " & pdfTool)
            ElseIf targetPrinter.IndexOf("Print to PDF", StringComparison.OrdinalIgnoreCase) >= 0 AndAlso settings.AutoSaveForMicrosoftPdf Then
                Logger.Info("Microsoft Print to PDF auto-save enabled -> '" & settings.PdfOutputDir & "' (no external PDF tool required for test mode)")
            Else
                Logger.Warn("Ghostscript (gswin64c.exe / gswin32c.exe) not detected. JPEG/PNG/Text will print via GDI, but PDF jobs to Epson/Canon/Brother require Ghostscript or [Rendering] PdfPrintTool.")
            End If

            _advertiseIp = MdnsResponder.DetectLocalIpv4(settings.AdvertiseIpAddress)
            _settings = settings
            _targetPrinter = targetPrinter
            _sharedPrinters = sharedPrinters
            _isMultiPrinter = isMulti
            _defaultAliasPrinter = defaultAlias
            _jobManager = New JobManager(settings, Path.Combine(baseDir, settings.TempDir))

            _httpServer = New IppHttpServer(settings, _sharedPrinters, _jobManager, _advertiseIp.ToString())
            _httpServer.UpdateDefaultAliasPrinter(_defaultAliasPrinter)
            _mdns = New MdnsResponder(settings, _advertiseIp, _sharedPrinters)
            _wsd = New WsdResponder(settings, _advertiseIp, _sharedPrinters)

            If Environment.UserInteractive Then
                RegisterShutdownHandlers()
            End If

            Try
                _httpServer.Start()
                _mdns.Start()
                _wsd.Start()
                _defaultPrinterTimer = New Timer(AddressOf OnDefaultPrinterTimer, Nothing, DefaultPrinterPollMs, DefaultPrinterPollMs)
                _memoryTrimTimer = New Timer(AddressOf OnMemoryTrimTimer, Nothing, 5000, MemoryTrimIntervalMs)
                If Not _networkHandlerRegistered Then
                    AddHandler NetworkChange.NetworkAddressChanged, AddressOf OnNetworkAddressChanged
                    _networkHandlerRegistered = True
                End If
                Return True
            Catch ex As Exception
                Logger.Error("Failed to start IPP server", ex)
                ShutdownServer("startup failure")
                Return False
            End Try

        End Function

        Private Sub HideConsoleWindow()
            Try
                Dim hwnd As IntPtr = GetConsoleWindow()
                If hwnd <> IntPtr.Zero Then
                    ShowWindow(hwnd, SW_HIDE)
                End If
            Catch
            End Try
        End Sub

        Private Sub PrintUsage()
            Console.WriteLine("Usage: IppBridgePrinter.exe [options] [path\to\ippserver.ini]")
            Console.WriteLine("  --console, -c      Show interactive console (overrides RunInBackground=true)")
            Console.WriteLine("  --background, -b   Hide console window and run silently in the background")
            Console.WriteLine("  --install          Register as a Windows Service (Administrator required)")
            Console.WriteLine("  --uninstall        Stop and remove the Windows Service (Administrator required)")
            Console.WriteLine("  --service          Run hosted by the Windows Service Control Manager (SCM)")
        End Sub

        Private Sub OnDefaultPrinterTimer(state As Object)

            If _exitEvent.WaitOne(0) OrElse Volatile.Read(_shutdownStarted) <> 0 Then
                Return
            End If

            CheckAndApplyIpChange("DHCP/LAN IP change detected")

            Try
                Dim followDefaultSingle As Boolean = False
                Dim followDefaultMulti As Boolean = False
                Dim previousPrinter As String = String.Empty

                SyncLock _stateLock

                    If _settings Is Nothing Then Return

                    If _isMultiPrinter Then
                        followDefaultMulti = True
                        previousPrinter = If(_defaultAliasPrinter IsNot Nothing, _defaultAliasPrinter.TargetPrinterName, String.Empty)
                    Else
                        followDefaultSingle = String.IsNullOrWhiteSpace(_settings.TargetPrinterName)
                        previousPrinter = _targetPrinter
                    End If

                End SyncLock

                If Not followDefaultSingle AndAlso Not followDefaultMulti Then
                    Return
                End If

                Dim currentDefault As String = WinSpooler.ResolvePrinterName(String.Empty)

                If String.IsNullOrWhiteSpace(currentDefault) Then
                    Return
                End If

                If String.Equals(currentDefault, previousPrinter, StringComparison.OrdinalIgnoreCase) Then
                    Return
                End If

                SyncLock _stateLock

                    If _settings Is Nothing Then Return

                    If _isMultiPrinter Then

                        Dim curAliasName As String = If(_defaultAliasPrinter IsNot Nothing, _defaultAliasPrinter.TargetPrinterName, String.Empty)

                        If String.Equals(currentDefault, curAliasName, StringComparison.OrdinalIgnoreCase) Then
                            Return
                        End If

                        _defaultAliasPrinter = IniConfig.BuildDefaultAliasPrinter(_settings, currentDefault, _displayNameTemplate, _serviceNameTemplate)
                        _httpServer.UpdateDefaultAliasPrinter(_defaultAliasPrinter)
                        Logger.Info(String.Format("Windows default printer changed: unadvertised '{0}' now redirects to '{1}' (mDNS/WSD unchanged).",
                                                  _defaultAliasPrinter.ResourcePath, currentDefault))
                        Return
                    End If

                    If Not String.IsNullOrWhiteSpace(_settings.TargetPrinterName) Then
                        Return
                    End If

                    If String.Equals(currentDefault, _targetPrinter, StringComparison.OrdinalIgnoreCase) Then
                        Return
                    End If

                    Dim singleList As New List(Of String)()

                    singleList.Add(currentDefault)
                    ApplyActivePrintersLocked(singleList, "Windows default printer changed")

                End SyncLock

            Catch ex As Exception
                Logger.Debug("Default printer watcher check failed: " & ex.Message)
            End Try

        End Sub

        Private Function ResolveConfiguredPrinters(rawSetting As String) As List(Of String)

            Dim parsed As List(Of String) = IniConfig.ParseTargetPrinterNames(rawSetting)

            If parsed.Count = 0 Then
                Dim defPrinter As String = WinSpooler.ResolvePrinterName(String.Empty)
                parsed.Add(defPrinter)
            End If

            Return parsed

        End Function

        Private Sub ApplyActivePrintersLocked(targetNames As List(Of String), reason As String)

            _settings.DisplayName = _displayNameTemplate
            _settings.ServiceName = _serviceNameTemplate

            Dim newShared As List(Of SharedPrinterEntry) = IniConfig.BuildSharedPrinters(_settings, targetNames, _displayNameTemplate, _serviceNameTemplate)
            Dim primaryPrinter As String = newShared(0).TargetPrinterName

            IniConfig.ApplyResolvedNames(_settings, primaryPrinter)

            _targetPrinter = primaryPrinter
            _sharedPrinters = newShared
            _isMultiPrinter = (newShared.Count > 1)

            If _isMultiPrinter Then
                Dim curDef As String = WinSpooler.ResolvePrinterName(String.Empty)
                _defaultAliasPrinter = IniConfig.BuildDefaultAliasPrinter(_settings, curDef, _displayNameTemplate, _serviceNameTemplate)
            Else
                _defaultAliasPrinter = Nothing
            End If

            _jobManager.UpdateSettings(_settings)
            _httpServer.UpdateConfig(_settings, _sharedPrinters)
            _httpServer.UpdateDefaultAliasPrinter(_defaultAliasPrinter)

            Try

                If _mdns IsNot Nothing Then
                    _mdns.[Stop]()
                End If

                _mdns = New MdnsResponder(_settings, _advertiseIp, _sharedPrinters)
                _mdns.Start()

            Catch ex As Exception
                Logger.Warn("Error restarting mDNS responder: " & ex.Message)
            End Try

            Try

                If _wsd IsNot Nothing Then
                    _wsd.[Stop]()
                End If

                _wsd = New WsdResponder(_settings, _advertiseIp, _sharedPrinters)
                _wsd.Start()

            Catch ex As Exception
                Logger.Warn("Error restarting WSD responder: " & ex.Message)
            End Try

            Logger.Info(String.Format("{0}: {1} active printer(s) | primary -> '{2}' | PrintMode: {3}",
                                      reason, _sharedPrinters.Count, _targetPrinter, _settings.PrintMode))

        End Sub



        Private Sub OnNetworkAddressChanged(sender As Object, e As EventArgs)

            If _exitEvent.WaitOne(0) OrElse Volatile.Read(_shutdownStarted) <> 0 Then
                Return
            End If

            ThreadPool.QueueUserWorkItem(Sub(state As Object)
                                             CheckAndApplyIpChange("Network address changed")
                                         End Sub)

        End Sub

        Private Sub CheckAndApplyIpChange(reason As String)

            If _exitEvent.WaitOne(0) OrElse Volatile.Read(_shutdownStarted) <> 0 Then
                Return
            End If

            Try
                Dim explicitIp As String = String.Empty
                Dim oldIp As IPAddress = Nothing

                SyncLock _stateLock
                    If _settings Is Nothing Then Return
                    explicitIp = _settings.AdvertiseIpAddress
                    oldIp = _advertiseIp
                End SyncLock

                ' Honor an explicitly pinned AdvertiseIpAddress in ippserver.ini.
                If Not String.IsNullOrWhiteSpace(explicitIp) Then
                    Return
                End If

                Dim detectedIp As IPAddress = MdnsResponder.DetectLocalIpv4(String.Empty)

                ' Keep the previous LAN IP during brief disconnects/reconnects.
                If detectedIp Is Nothing OrElse IPAddress.IsLoopback(detectedIp) Then
                    Return
                End If

                If oldIp IsNot Nothing AndAlso detectedIp.Equals(oldIp) Then
                    Return
                End If

                SyncLock _stateLock

                    If _settings Is Nothing OrElse Not String.IsNullOrWhiteSpace(_settings.AdvertiseIpAddress) Then
                        Return
                    End If

                    If _advertiseIp IsNot Nothing AndAlso detectedIp.Equals(_advertiseIp) Then
                        Return
                    End If

                    Dim prevIpStr As String = If(_advertiseIp IsNot Nothing, _advertiseIp.ToString(), "none")
                    _advertiseIp = detectedIp

                    If _httpServer IsNot Nothing Then
                        _httpServer.UpdateAdvertisedIp(_advertiseIp.ToString())
                    End If

                    Try
                        If _mdns IsNot Nothing Then
                            _mdns.[Stop]()
                        End If
                        _mdns = New MdnsResponder(_settings, _advertiseIp, _sharedPrinters)
                        _mdns.Start()
                    Catch ex As Exception
                        Logger.Warn("Error restarting mDNS responder after IP change: " & ex.Message)
                    End Try

                    Try
                        If _wsd IsNot Nothing Then
                            _wsd.[Stop]()
                        End If
                        _wsd = New WsdResponder(_settings, _advertiseIp, _sharedPrinters)
                        _wsd.Start()
                    Catch ex As Exception
                        Logger.Warn("Error restarting WSD responder after IP change: " & ex.Message)
                    End Try

                    Logger.Info(String.Format("{0}: advertised IP changed {1} -> {2} (re-advertised mDNS/WSD).",
                                              reason, prevIpStr, _advertiseIp.ToString()))

                End SyncLock

            Catch ex As Exception
                Logger.Debug("IP change check failed: " & ex.Message)
            End Try

        End Sub

        Private Sub OnMemoryTrimTimer(state As Object)
            RequestMemoryTrim(MemoryTrimCooldownSeconds)
        End Sub

        Friend Sub RequestMemoryTrim(Optional cooldownSeconds As Integer = MemoryTrimCooldownSeconds)

            If _exitEvent.WaitOne(0) OrElse Volatile.Read(_shutdownStarted) <> 0 Then
                Return
            End If

            Dim nowTicks As Long = DateTime.UtcNow.Ticks
            Dim prevTicks As Long = Interlocked.Read(_lastTrimTicks)

            If prevTicks > 0 AndAlso TimeSpan.FromTicks(nowTicks - prevTicks).TotalSeconds < cooldownSeconds Then
                Return
            End If

            If Interlocked.CompareExchange(_trimRunning, 1, 0) <> 0 Then
                Return
            End If

            ThreadPool.QueueUserWorkItem(AddressOf ExecuteMemoryTrim)

        End Sub

        Private Sub ExecuteMemoryTrim(state As Object)

            Try
                If _exitEvent.WaitOne(0) OrElse Volatile.Read(_shutdownStarted) <> 0 Then
                    Return
                End If

                ' Skip trimming while a print job is actively in flight.
                Dim jm As JobManager = _jobManager
                If jm IsNot Nothing Then
                    Dim active As List(Of PrintJobRecord) = jm.GetJobs("not-completed", 1)
                    If active IsNot Nothing AndAlso active.Count > 0 Then
                        Return
                    End If
                End If

                Interlocked.Exchange(_lastTrimTicks, DateTime.UtcNow.Ticks)

                GC.Collect()
                GC.WaitForPendingFinalizers()
                GC.Collect()

                If Environment.OSVersion.Platform = PlatformID.Win32NT Then
                    SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, New IntPtr(-1), New IntPtr(-1))
                End If
            Catch ex As Exception
                Logger.Debug("Memory trim skipped: " & ex.Message)
            Finally
                Interlocked.Exchange(_trimRunning, 0)
            End Try

        End Sub

        Private Sub RegisterShutdownHandlers()

            AddHandler Console.CancelKeyPress, AddressOf OnCancelKeyPress
            AddHandler AppDomain.CurrentDomain.ProcessExit, AddressOf OnProcessExit
            AddHandler AppDomain.CurrentDomain.UnhandledException, AddressOf OnUnhandledException

            _consoleCtrlHandler = AddressOf OnConsoleCtrl

            Try
                SetConsoleCtrlHandler(_consoleCtrlHandler, True)
            Catch ex As Exception
                Logger.Warn("Could not register Win32 SetConsoleCtrlHandler: " & ex.Message)
            End Try

        End Sub

        Private Sub OnCancelKeyPress(sender As Object, e As ConsoleCancelEventArgs)

            _exitEvent.Set()
            ShutdownServer(If(e.SpecialKey = ConsoleSpecialKey.ControlBreak, "Ctrl+Break", "Ctrl+C"))
            e.Cancel = False

        End Sub

        Private Sub OnProcessExit(sender As Object, e As EventArgs)
            _exitEvent.Set()
            ShutdownServer("ProcessExit")
        End Sub

        Private Sub OnUnhandledException(sender As Object, e As UnhandledExceptionEventArgs)

            Dim ex As Exception = TryCast(e.ExceptionObject, Exception)

            Logger.Error("Unhandled exception", ex)

            If e.IsTerminating Then
                _exitEvent.Set()
                ShutdownServer("UnhandledException")
            End If

        End Sub

        Private Function OnConsoleCtrl(ctrlType As Integer) As Boolean

            Select Case ctrlType
                Case CTRL_C_EVENT
                    _exitEvent.Set()
                    ShutdownServer("CTRL_C_EVENT")
                    Return False
                Case CTRL_BREAK_EVENT
                    _exitEvent.Set()
                    ShutdownServer("CTRL_BREAK_EVENT")
                    Return False
                Case CTRL_CLOSE_EVENT
                    _exitEvent.Set()
                    ShutdownServer("CTRL_CLOSE_EVENT (window closed)")
                    Return False
                Case CTRL_LOGOFF_EVENT
                    _exitEvent.Set()
                    ShutdownServer("CTRL_LOGOFF_EVENT")
                    Return False
                Case CTRL_SHUTDOWN_EVENT
                    _exitEvent.Set()
                    ShutdownServer("CTRL_SHUTDOWN_EVENT")
                    Return False
                Case Else
                    Return False
            End Select

        End Function

        Friend Sub ShutdownServer(reason As String)

            ' Ensure shutdown runs exactly once even if multiple handlers fire concurrently.
            If Interlocked.Exchange(_shutdownStarted, 1) <> 0 Then
                Return
            End If

            _exitEvent.Set()
            Logger.Info("Shutting down IPP server (" & reason & ")...")

            Try
                If _defaultPrinterTimer IsNot Nothing Then
                    _defaultPrinterTimer.Dispose()
                    _defaultPrinterTimer = Nothing
                End If
            Catch
            End Try

            Try
                If _memoryTrimTimer IsNot Nothing Then
                    _memoryTrimTimer.Dispose()
                    _memoryTrimTimer = Nothing
                End If
            Catch
            End Try

            Try
                If _networkHandlerRegistered Then
                    RemoveHandler NetworkChange.NetworkAddressChanged, AddressOf OnNetworkAddressChanged
                    _networkHandlerRegistered = False
                End If
            Catch
            End Try

            Try
                If _mdns IsNot Nothing Then
                    _mdns.[Stop]()
                End If
            Catch ex As Exception
                Logger.Warn("Error stopping mDNS responder: " & ex.Message)
            End Try

            Try
                If _wsd IsNot Nothing Then
                    _wsd.[Stop]()
                End If
            Catch ex As Exception
                Logger.Warn("Error stopping WSD responder: " & ex.Message)
            End Try

            Try
                If _httpServer IsNot Nothing Then
                    _httpServer.[Stop]()
                End If
            Catch ex As Exception
                Logger.Warn("Error stopping HTTP server: " & ex.Message)
            End Try

            Logger.Info("Server stopped.")

        End Sub

        Private Sub PrintInstalledPrinters()

            Dim printers As List(Of String) = WinSpooler.ListInstalledPrinters()

            Console.WriteLine("Installed Windows printers:")

            If printers.Count = 0 Then
                Console.WriteLine("  (none found)")
            Else
                For Each p As String In printers
                    Console.WriteLine("  - " & p)
                Next
            End If

        End Sub

    End Module

End Namespace
