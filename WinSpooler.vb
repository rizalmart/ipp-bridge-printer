Imports Microsoft.Win32
Imports System.Drawing.Printing
Imports System.IO
Imports System.Runtime.InteropServices

Namespace IppServer

    Public Class PrinterStatusInfo
        Public Property PrinterName As String = String.Empty
        Public Property Exists As Boolean = False
        Public Property IsAcceptingJobs As Boolean = True
        Public Property IppState As Integer = 3 ' 3=idle, 4=processing, 5=stopped
        Public Property IppStateReasons As New List(Of String)()
        Public Property RawStatusFlags As UInteger = 0
        Public Property QueuedJobs As Integer = 0
        Public Property DriverName As String = String.Empty
        Public Property PortName As String = String.Empty
        Public Property StatusMessage As String = String.Empty
    End Class

    Public Class SpoolerJobStatus
        Public Property WindowsJobId As Integer = 0
        Public Property Found As Boolean = False
        Public Property IppState As Integer = 3 ' 3=pending, 4=pending-held, 5=processing, 6=processing-stopped, 7=canceled, 8=aborted, 9=completed
        Public Property IppStateReason As String = "none"
        Public Property RawStatusFlags As UInteger = 0
        Public Property TotalPages As Integer = 0
        Public Property PagesPrinted As Integer = 0
        Public Property SizeBytes As Integer = 0
        Public Property DocumentName As String = String.Empty
        Public Property UserName As String = String.Empty
        Public Property StatusText As String = String.Empty
    End Class

    Public NotInheritable Class WinSpooler
        ' Printer status flags from winspool.h
        Public Const PRINTER_STATUS_PAUSED As UInteger = &H1UI
        Public Const PRINTER_STATUS_ERROR As UInteger = &H2UI
        Public Const PRINTER_STATUS_PENDING_DELETION As UInteger = &H4UI
        Public Const PRINTER_STATUS_PAPER_JAM As UInteger = &H8UI
        Public Const PRINTER_STATUS_PAPER_OUT As UInteger = &H10UI
        Public Const PRINTER_STATUS_MANUAL_FEED As UInteger = &H20UI
        Public Const PRINTER_STATUS_PAPER_PROBLEM As UInteger = &H40UI
        Public Const PRINTER_STATUS_OFFLINE As UInteger = &H80UI
        Public Const PRINTER_STATUS_IO_ACTIVE As UInteger = &H100UI
        Public Const PRINTER_STATUS_BUSY As UInteger = &H200UI
        Public Const PRINTER_STATUS_PRINTING As UInteger = &H400UI
        Public Const PRINTER_STATUS_OUTPUT_BIN_FULL As UInteger = &H800UI
        Public Const PRINTER_STATUS_NOT_AVAILABLE As UInteger = &H1000UI
        Public Const PRINTER_STATUS_WAITING As UInteger = &H2000UI
        Public Const PRINTER_STATUS_PROCESSING As UInteger = &H4000UI
        Public Const PRINTER_STATUS_INITIALIZING As UInteger = &H8000UI
        Public Const PRINTER_STATUS_WARMING_UP As UInteger = &H10000UI
        Public Const PRINTER_STATUS_TONER_LOW As UInteger = &H20000UI
        Public Const PRINTER_STATUS_NO_TONER As UInteger = &H40000UI
        Public Const PRINTER_STATUS_PAGE_PUNT As UInteger = &H80000UI
        Public Const PRINTER_STATUS_USER_INTERVENTION As UInteger = &H100000UI
        Public Const PRINTER_STATUS_OUT_OF_MEMORY As UInteger = &H200000UI
        Public Const PRINTER_STATUS_DOOR_OPEN As UInteger = &H400000UI
        Public Const PRINTER_STATUS_SERVER_UNKNOWN As UInteger = &H800000UI
        Public Const PRINTER_STATUS_POWER_SAVE As UInteger = &H1000000UI

        ' Job status flags from winspool.h
        Public Const JOB_STATUS_PAUSED As UInteger = &H1UI
        Public Const JOB_STATUS_ERROR As UInteger = &H2UI
        Public Const JOB_STATUS_DELETING As UInteger = &H4UI
        Public Const JOB_STATUS_SPOOLING As UInteger = &H8UI
        Public Const JOB_STATUS_PRINTING As UInteger = &H10UI
        Public Const JOB_STATUS_OFFLINE As UInteger = &H20UI
        Public Const JOB_STATUS_PAPEROUT As UInteger = &H40UI
        Public Const JOB_STATUS_PRINTED As UInteger = &H80UI
        Public Const JOB_STATUS_DELETED As UInteger = &H100UI
        Public Const JOB_STATUS_BLOCKED_DEVQ As UInteger = &H200UI
        Public Const JOB_STATUS_USER_INTERVENTION As UInteger = &H400UI
        Public Const JOB_STATUS_RESTART As UInteger = &H800UI
        Public Const JOB_STATUS_COMPLETE As UInteger = &H1000UI
        Public Const JOB_STATUS_RETAINED As UInteger = &H2000UI

        Private Const JOB_CONTROL_CANCEL As Integer = 3
        Private Const PRINTER_ATTRIBUTE_WORK_OFFLINE As UInteger = &H400UI

        <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Unicode)>
        Private Structure DOC_INFO_1
            <MarshalAs(UnmanagedType.LPWStr)> Public pDocName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pOutputFile As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pDataType As String
        End Structure

        <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Unicode)>
        Private Structure PRINTER_INFO_2
            <MarshalAs(UnmanagedType.LPWStr)> Public pServerName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pPrinterName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pShareName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pPortName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pDriverName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pComment As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pLocation As String
            Public pDevMode As IntPtr
            <MarshalAs(UnmanagedType.LPWStr)> Public pSepFile As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pPrintProcessor As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pDatatype As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pParameters As String
            Public pSecurityDescriptor As IntPtr
            Public Attributes As UInteger
            Public Priority As UInteger
            Public DefaultPriority As UInteger
            Public StartTime As UInteger
            Public UntilTime As UInteger
            Public Status As UInteger
            Public cJobs As UInteger
            Public AveragePPM As UInteger
        End Structure

        <StructLayout(LayoutKind.Sequential, CharSet:=CharSet.Unicode)>
        Private Structure JOB_INFO_1
            Public JobId As Integer
            <MarshalAs(UnmanagedType.LPWStr)> Public pPrinterName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pMachineName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pUserName As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pDocument As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pDatatype As String
            <MarshalAs(UnmanagedType.LPWStr)> Public pStatus As String
            Public Status As UInteger
            Public Priority As UInteger
            Public Position As UInteger
            Public TotalPages As Integer
            Public PagesPrinted As Integer
            Public Submitted As SYSTEMTIME
        End Structure

        <StructLayout(LayoutKind.Sequential)>
        Private Structure SYSTEMTIME
            Public wYear As UShort
            Public wMonth As UShort
            Public wDayOfWeek As UShort
            Public wDay As UShort
            Public wHour As UShort
            Public wMinute As UShort
            Public wSecond As UShort
            Public wMilliseconds As UShort
        End Structure

        <DllImport("winspool.drv", EntryPoint:="OpenPrinterW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function OpenPrinter(src As String, ByRef hPrinter As IntPtr, pd As IntPtr) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="ClosePrinter", SetLastError:=True)>
        Private Shared Function ClosePrinter(hPrinter As IntPtr) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="GetPrinterW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function GetPrinter(hPrinter As IntPtr, level As Integer, pPrinter As IntPtr, cbBuf As Integer, ByRef pcbNeeded As Integer) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="StartDocPrinterW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function StartDocPrinter(hPrinter As IntPtr, level As Integer, ByRef di As DOC_INFO_1) As Integer
        End Function

        <DllImport("winspool.drv", EntryPoint:="EndDocPrinter", SetLastError:=True)>
        Private Shared Function EndDocPrinter(hPrinter As IntPtr) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="StartPagePrinter", SetLastError:=True)>
        Private Shared Function StartPagePrinter(hPrinter As IntPtr) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="EndPagePrinter", SetLastError:=True)>
        Private Shared Function EndPagePrinter(hPrinter As IntPtr) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="WritePrinter", SetLastError:=True)>
        Private Shared Function WritePrinter(hPrinter As IntPtr, pBytes As IntPtr, dwCount As Integer, ByRef dwWritten As Integer) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="GetJobW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function GetJob(hPrinter As IntPtr, jobId As Integer, level As Integer, pJob As IntPtr, cbBuf As Integer, ByRef pcbNeeded As Integer) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="SetJobW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function SetJob(hPrinter As IntPtr, jobId As Integer, level As Integer, pJob As IntPtr, command As Integer) As Boolean
        End Function

        <DllImport("winspool.drv", EntryPoint:="GetDefaultPrinterW", SetLastError:=True, CharSet:=CharSet.Unicode)>
        Private Shared Function GetDefaultPrinterWin32(pszBuffer As StringBuilder, ByRef pcchBuffer As Integer) As Boolean
        End Function

        Private Sub New()
        End Sub

        Public Shared Function ListInstalledPrinters() As List(Of String)

            Dim list As New List(Of String)()

            Try
                For Each name As String In PrinterSettings.InstalledPrinters
                    list.Add(name)
                Next
            Catch ex As Exception
                Logger.Error("Failed to enumerate installed printers", ex)
            End Try

            Return list

        End Function

        Public Shared Function ResolvePrinterName(configuredName As String) As String

            If Not String.IsNullOrWhiteSpace(configuredName) Then
                Return configuredName.Trim()
            End If

            ' When running as a Windows Service (LocalSystem / Session 0), HKCU belongs to SYSTEM
            ' which usually has no default printer, causing PrinterSettings to fall back to the
            ' last enumerated printer. Check the logged-in interactive user's registry hive first.
            If Not Environment.UserInteractive Then
                Dim userDefault As String = TryGetInteractiveUserDefaultPrinter()
                If Not String.IsNullOrWhiteSpace(userDefault) Then
                    Return userDefault
                End If
            End If

            ' Query exact Win32 default printer for the current account without PrinterSettings fallback.
            Dim win32Default As String = TryGetWin32DefaultPrinter()
            If Not String.IsNullOrWhiteSpace(win32Default) Then
                Return win32Default
            End If

            Try
                Dim ps As New PrinterSettings()

                If ps.IsValid AndAlso Not String.IsNullOrWhiteSpace(ps.PrinterName) Then
                    Return ps.PrinterName
                End If

            Catch ex As Exception
                Logger.Warn("Could not read default Windows printer: " & ex.Message)
            End Try

            Return String.Empty

        End Function

        Private Shared Function TryGetWin32DefaultPrinter() As String

            Try
                Dim size As Integer = 0
                GetDefaultPrinterWin32(Nothing, size)
                If size <= 0 Then
                    Return String.Empty
                End If

                Dim sb As New StringBuilder(size)
                If GetDefaultPrinterWin32(sb, size) Then
                    Return sb.ToString().Trim()
                End If
            Catch
            End Try

            Return String.Empty

        End Function

        Private Shared Function TryGetInteractiveUserDefaultPrinter() As String

            Try
                Const subKeyPath As String = "Software\Microsoft\Windows NT\CurrentVersion\Windows"
                Dim sidNames() As String = Registry.Users.GetSubKeyNames()

                For Each sid As String In sidNames

                    If Not sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) Then
                        Continue For
                    End If

                    If sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) Then
                        Continue For
                    End If

                    Using key As RegistryKey = Registry.Users.OpenSubKey(sid & "\" & subKeyPath)
                        If key Is Nothing Then Continue For

                        Dim deviceRaw As String = TryCast(key.GetValue("Device"), String)
                        If String.IsNullOrWhiteSpace(deviceRaw) Then Continue For

                        Dim printerName As String = ParseDevicePrinterName(deviceRaw)
                        If Not String.IsNullOrWhiteSpace(printerName) Then
                            Return printerName
                        End If
                    End Using

                Next
            Catch ex As Exception
                Logger.Debug("Could not read interactive user default printer from HKU: " & ex.Message)
            End Try

            Return String.Empty

        End Function

        Private Shared Function ParseDevicePrinterName(deviceValue As String) As String

            If String.IsNullOrWhiteSpace(deviceValue) Then
                Return String.Empty
            End If

            Dim winspoolIdx As Integer = deviceValue.IndexOf(",winspool", StringComparison.OrdinalIgnoreCase)
            If winspoolIdx > 0 Then
                Return deviceValue.Substring(0, winspoolIdx).Trim()
            End If

            Dim commaIdx As Integer = deviceValue.IndexOf(","c)
            If commaIdx > 0 Then
                Return deviceValue.Substring(0, commaIdx).Trim()
            End If

            Return deviceValue.Trim()

        End Function

        Public Shared Function SendRawData(printerName As String, documentName As String, data As Byte(), ByRef windowsJobId As Integer, ByRef errorMessage As String) As Boolean

            windowsJobId = 0
            errorMessage = String.Empty

            If String.IsNullOrWhiteSpace(printerName) Then
                errorMessage = "Target printer name is empty."
                Return False
            End If

            If data Is Nothing OrElse data.Length = 0 Then
                errorMessage = "Print job data is empty."
                Return False
            End If

            Dim hPrinter As IntPtr = IntPtr.Zero
            Dim docStarted As Boolean = False
            Dim pageStarted As Boolean = False
            Dim unmanagedBytes As IntPtr = IntPtr.Zero

            Try

                If Not OpenPrinter(printerName, hPrinter, IntPtr.Zero) OrElse hPrinter = IntPtr.Zero Then
                    errorMessage = String.Format("OpenPrinter('{0}') failed. Win32Error={1}", printerName, Marshal.GetLastWin32Error())
                    Return False
                End If

                Dim di As New DOC_INFO_1()

                di.pDocName = If(String.IsNullOrWhiteSpace(documentName), "IPP Print Job", documentName)
                di.pOutputFile = Nothing
                di.pDataType = "RAW"

                windowsJobId = StartDocPrinter(hPrinter, 1, di)

                If windowsJobId <= 0 Then
                    errorMessage = String.Format("StartDocPrinter failed. Win32Error={0}", Marshal.GetLastWin32Error())
                    Return False
                End If

                docStarted = True

                If Not StartPagePrinter(hPrinter) Then
                    errorMessage = String.Format("StartPagePrinter failed. Win32Error={0}", Marshal.GetLastWin32Error())
                    Return False
                End If

                pageStarted = True

                unmanagedBytes = Marshal.AllocCoTaskMem(data.Length)

                Marshal.Copy(data, 0, unmanagedBytes, data.Length)

                Dim offset As Integer = 0

                While offset < data.Length

                    Dim remaining As Integer = data.Length - offset
                    Dim chunkSize As Integer = Math.Min(remaining, 65536)
                    Dim chunkPtr As New IntPtr(unmanagedBytes.ToInt64() + offset)
                    Dim written As Integer = 0

                    If Not WritePrinter(hPrinter, chunkPtr, chunkSize, written) OrElse written <= 0 Then
                        errorMessage = String.Format("WritePrinter failed at offset {0}. Win32Error={1}", offset, Marshal.GetLastWin32Error())
                        Return False
                    End If

                    offset += written

                End While

                Return True
            Catch ex As Exception
                errorMessage = ex.Message
                Return False
            Finally

                If unmanagedBytes <> IntPtr.Zero Then
                    Marshal.FreeCoTaskMem(unmanagedBytes)
                End If

                If pageStarted Then
                    EndPagePrinter(hPrinter)
                End If

                If docStarted Then
                    EndDocPrinter(hPrinter)
                End If

                If hPrinter <> IntPtr.Zero Then
                    ClosePrinter(hPrinter)
                End If

            End Try

        End Function

        Public Shared Function SendRawFile(printerName As String, documentName As String, filePath As String, ByRef windowsJobId As Integer, ByRef errorMessage As String) As Boolean

            Try

                Dim bytes() As Byte = File.ReadAllBytes(filePath)

                Return SendRawData(printerName, documentName, bytes, windowsJobId, errorMessage)

            Catch ex As Exception
                windowsJobId = 0
                errorMessage = ex.Message
                Return False
            End Try

        End Function

        Public Shared Function CancelJob(printerName As String, windowsJobId As Integer, ByRef errorMessage As String) As Boolean

            errorMessage = String.Empty

            Dim hPrinter As IntPtr = IntPtr.Zero

            Try

                If Not OpenPrinter(printerName, hPrinter, IntPtr.Zero) OrElse hPrinter = IntPtr.Zero Then
                    errorMessage = String.Format("OpenPrinter('{0}') failed. Win32Error={1}", printerName, Marshal.GetLastWin32Error())
                    Return False
                End If

                If Not SetJob(hPrinter, windowsJobId, 0, IntPtr.Zero, JOB_CONTROL_CANCEL) Then
                    errorMessage = String.Format("SetJob(CANCEL, {0}) failed. Win32Error={1}", windowsJobId, Marshal.GetLastWin32Error())
                    Return False
                End If

                Return True

            Catch ex As Exception
                errorMessage = ex.Message
                Return False
            Finally
                If hPrinter <> IntPtr.Zero Then
                    ClosePrinter(hPrinter)
                End If
            End Try

        End Function

        Public Shared Function GetPrinterStatus(printerName As String) As PrinterStatusInfo

            Dim info As New PrinterStatusInfo()

            info.PrinterName = printerName

            If String.IsNullOrWhiteSpace(printerName) Then
                info.Exists = False
                info.IsAcceptingJobs = False
                info.IppState = 5
                info.IppStateReasons.Add("other-error")
                info.StatusMessage = "No target printer configured."
                Return info
            End If

            Dim hPrinter As IntPtr = IntPtr.Zero
            Dim pAddr As IntPtr = IntPtr.Zero

            Try
                If Not OpenPrinter(printerName, hPrinter, IntPtr.Zero) OrElse hPrinter = IntPtr.Zero Then
                    info.Exists = False
                    info.IsAcceptingJobs = False
                    info.IppState = 5
                    info.IppStateReasons.Add("offline-report")
                    info.StatusMessage = String.Format("Cannot open printer '{0}' (Win32Error={1})", printerName, Marshal.GetLastWin32Error())
                    Return info
                End If

                Dim needed As Integer = 0

                GetPrinter(hPrinter, 2, IntPtr.Zero, 0, needed)

                If needed <= 0 Then
                    info.Exists = True
                    info.IppState = 3
                    info.IppStateReasons.Add("none")
                    info.StatusMessage = "Idle (no status buffer returned)"
                    Return info
                End If

                pAddr = Marshal.AllocHGlobal(needed)

                If Not GetPrinter(hPrinter, 2, pAddr, needed, needed) Then
                    info.Exists = True
                    info.IppState = 5
                    info.IppStateReasons.Add("other-error")
                    info.StatusMessage = String.Format("GetPrinter failed (Win32Error={0})", Marshal.GetLastWin32Error())
                    Return info
                End If

                Dim pi2 As PRINTER_INFO_2 = CType(Marshal.PtrToStructure(pAddr, GetType(PRINTER_INFO_2)), PRINTER_INFO_2)

                info.Exists = True
                info.RawStatusFlags = pi2.Status
                info.QueuedJobs = CInt(pi2.cJobs)
                info.DriverName = If(pi2.pDriverName, String.Empty)
                info.PortName = If(pi2.pPortName, String.Empty)

                Dim flags As UInteger = pi2.Status
                Dim workOffline As Boolean = ((pi2.Attributes And PRINTER_ATTRIBUTE_WORK_OFFLINE) <> 0UI)

                ' Map Windows status flags to IPP printer-state-reasons
                If (flags And PRINTER_STATUS_PAUSED) <> 0UI Then info.IppStateReasons.Add("paused")
                If (flags And PRINTER_STATUS_PAPER_JAM) <> 0UI Then info.IppStateReasons.Add("media-jam-error")
                If (flags And PRINTER_STATUS_PAPER_OUT) <> 0UI Then info.IppStateReasons.Add("media-empty-error")
                If (flags And PRINTER_STATUS_MANUAL_FEED) <> 0UI Then info.IppStateReasons.Add("media-needed-warning")
                If (flags And PRINTER_STATUS_PAPER_PROBLEM) <> 0UI Then info.IppStateReasons.Add("media-empty-warning")
                If (flags And PRINTER_STATUS_OFFLINE) <> 0UI OrElse workOffline Then info.IppStateReasons.Add("offline-report")
                If (flags And PRINTER_STATUS_DOOR_OPEN) <> 0UI Then info.IppStateReasons.Add("door-open-error")
                If (flags And PRINTER_STATUS_TONER_LOW) <> 0UI Then info.IppStateReasons.Add("toner-low-warning")
                If (flags And PRINTER_STATUS_NO_TONER) <> 0UI Then info.IppStateReasons.Add("toner-empty-error")
                If (flags And PRINTER_STATUS_OUTPUT_BIN_FULL) <> 0UI Then info.IppStateReasons.Add("output-area-full-warning")
                If (flags And PRINTER_STATUS_ERROR) <> 0UI Then info.IppStateReasons.Add("other-error")
                If (flags And PRINTER_STATUS_USER_INTERVENTION) <> 0UI Then info.IppStateReasons.Add("paused")
                If (flags And PRINTER_STATUS_NOT_AVAILABLE) <> 0UI OrElse (flags And PRINTER_STATUS_PENDING_DELETION) <> 0UI Then
                    info.IppStateReasons.Add("shutdown")
                    info.IsAcceptingJobs = False
                End If

                ' Determine IPP printer-state (3=idle, 4=processing, 5=stopped)
                Dim isStopped As Boolean =
                    (flags And (PRINTER_STATUS_PAUSED Or PRINTER_STATUS_ERROR Or PRINTER_STATUS_PAPER_JAM Or
                                PRINTER_STATUS_PAPER_OUT Or PRINTER_STATUS_OFFLINE Or PRINTER_STATUS_NO_TONER Or
                                PRINTER_STATUS_DOOR_OPEN Or PRINTER_STATUS_NOT_AVAILABLE Or
                                PRINTER_STATUS_PENDING_DELETION Or PRINTER_STATUS_USER_INTERVENTION)) <> 0UI OrElse workOffline

                Dim isProcessing As Boolean =
                    (flags And (PRINTER_STATUS_PRINTING Or PRINTER_STATUS_PROCESSING Or PRINTER_STATUS_IO_ACTIVE Or
                                PRINTER_STATUS_BUSY Or PRINTER_STATUS_WAITING Or PRINTER_STATUS_INITIALIZING Or
                                PRINTER_STATUS_WARMING_UP)) <> 0UI OrElse info.QueuedJobs > 0

                If isStopped Then
                    info.IppState = 5 ' stopped
                    info.StatusMessage = "Stopped (" & String.Join(", ", info.IppStateReasons.ToArray()) & ")"
                ElseIf isProcessing Then
                    info.IppState = 4 ' processing
                    info.StatusMessage = String.Format("Processing ({0} queued job(s))", info.QueuedJobs)
                Else
                    info.IppState = 3 ' idle
                    info.StatusMessage = "Idle"
                End If

                If info.IppStateReasons.Count = 0 Then
                    info.IppStateReasons.Add("none")
                End If

                Return info

            Catch ex As Exception
                info.Exists = False
                info.IppState = 5
                info.IppStateReasons.Clear()
                info.IppStateReasons.Add("other-error")
                info.StatusMessage = "Error: " & ex.Message
                Return info
            Finally
                If pAddr <> IntPtr.Zero Then Marshal.FreeHGlobal(pAddr)
                If hPrinter <> IntPtr.Zero Then ClosePrinter(hPrinter)
            End Try

        End Function

        Public Shared Function GetJobStatus(printerName As String, windowsJobId As Integer) As SpoolerJobStatus

            Dim js As New SpoolerJobStatus()

            js.WindowsJobId = windowsJobId

            If windowsJobId <= 0 OrElse String.IsNullOrWhiteSpace(printerName) Then
                Return js
            End If

            Dim hPrinter As IntPtr = IntPtr.Zero
            Dim pAddr As IntPtr = IntPtr.Zero

            Try

                If Not OpenPrinter(printerName, hPrinter, IntPtr.Zero) OrElse hPrinter = IntPtr.Zero Then
                    Return js
                End If

                Dim needed As Integer = 0

                GetJob(hPrinter, windowsJobId, 1, IntPtr.Zero, 0, needed)

                If needed <= 0 Then
                    Return js
                End If

                pAddr = Marshal.AllocHGlobal(needed)

                If Not GetJob(hPrinter, windowsJobId, 1, pAddr, needed, needed) Then
                    Return js
                End If

                Dim ji As JOB_INFO_1 = CType(Marshal.PtrToStructure(pAddr, GetType(JOB_INFO_1)), JOB_INFO_1)

                js.Found = True
                js.RawStatusFlags = ji.Status
                js.TotalPages = ji.TotalPages
                js.PagesPrinted = ji.PagesPrinted
                js.DocumentName = If(ji.pDocument, String.Empty)
                js.UserName = If(ji.pUserName, String.Empty)
                js.StatusText = If(ji.pStatus, String.Empty)

                Dim flags As UInteger = ji.Status

                If (flags And JOB_STATUS_DELETED) <> 0UI OrElse (flags And JOB_STATUS_DELETING) <> 0UI Then
                    js.IppState = 7 ' canceled
                    js.IppStateReason = "job-canceled-by-user"
                ElseIf (flags And JOB_STATUS_ERROR) <> 0UI OrElse (flags And JOB_STATUS_BLOCKED_DEVQ) <> 0UI Then
                    js.IppState = 6 ' processing-stopped
                    js.IppStateReason = "printer-stopped"
                ElseIf (flags And JOB_STATUS_PAPEROUT) <> 0UI OrElse (flags And JOB_STATUS_OFFLINE) <> 0UI Then
                    js.IppState = 6 ' processing-stopped
                    js.IppStateReason = "printer-stopped-partly"
                ElseIf (flags And JOB_STATUS_COMPLETE) <> 0UI OrElse (flags And JOB_STATUS_PRINTED) <> 0UI Then
                    js.IppState = 9 ' completed
                    js.IppStateReason = "job-completed-successfully"
                ElseIf (flags And JOB_STATUS_PAUSED) <> 0UI Then
                    js.IppState = 4 ' pending-held
                    js.IppStateReason = "job-hold-until-specified"
                ElseIf (flags And JOB_STATUS_PRINTING) <> 0UI Then
                    js.IppState = 5 ' processing
                    js.IppStateReason = "job-printing"
                ElseIf (flags And JOB_STATUS_SPOOLING) <> 0UI Then
                    js.IppState = 3 ' pending
                    js.IppStateReason = "job-incoming"
                Else
                    js.IppState = 3 ' pending
                    js.IppStateReason = "job-queued"
                End If

                Return js

            Catch ex As Exception
                Logger.Debug("GetJobStatus error for WinJob #" & windowsJobId.ToString() & ": " & ex.Message)
                Return js
            Finally
                If pAddr <> IntPtr.Zero Then Marshal.FreeHGlobal(pAddr)
                If hPrinter <> IntPtr.Zero Then ClosePrinter(hPrinter)
            End Try

        End Function

    End Class

End Namespace
