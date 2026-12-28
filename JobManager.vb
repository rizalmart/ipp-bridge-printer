Imports System.IO

Namespace IppServer

    Public Class PrintJobRecord
        Public Property IppJobId As Integer
        Public Property WindowsJobId As Integer
        Public Property TargetPrinterName As String = String.Empty
        Public Property JobName As String = "Untitled"
        Public Property OriginatingUser As String = "anonymous"
        Public Property DocumentFormat As String = "application/octet-stream"
        Public Property DispatchMode As String = String.Empty
        Public Property OutputPath As String = String.Empty
        Public Property CreatedAtUtc As DateTime = DateTime.UtcNow
        Public Property CompletedAtUtc As Nullable(Of DateTime)
        Public Property TimeAtCreationSeconds As Integer = 0
        Public Property IppState As Integer = 3 ' 3=pending, 4=pending-held, 5=processing, 6=processing-stopped, 7=canceled, 8=aborted, 9=completed
        Public Property StateReason As String = "job-incoming"
        Public Property BytesReceived As Long = 0
        Public Property ImpressionsCompleted As Integer = 0
        Public Property TotalPages As Integer = 0
        Public Property SpoolFilePath As String = String.Empty
        Public Property DocumentSubmitted As Boolean = False
        Public Property ErrorMessage As String = String.Empty
    End Class

    Public Class JobManager
        Private ReadOnly _syncLock As New Object()
        Private ReadOnly _jobs As New Dictionary(Of Integer, PrintJobRecord)()
        Private _nextJobId As Integer = 1
        Private ReadOnly _startTimeUtc As DateTime = DateTime.UtcNow
        Private ReadOnly _tempDir As String
        Private _settings As ServerSettings
        Private Const MaxHistoryJobs As Integer = 100

        Public Sub New(settings As ServerSettings, tempDir As String)
            _settings = settings
            _tempDir = If(String.IsNullOrWhiteSpace(tempDir), "spool_temp", tempDir)
            If Not Directory.Exists(_tempDir) Then
                Directory.CreateDirectory(_tempDir)
            End If
        End Sub

        Public Sub UpdateSettings(settings As ServerSettings)
            SyncLock _syncLock
                _settings = settings
            End SyncLock
        End Sub

        Public ReadOnly Property ServerStartTimeUtc As DateTime
            Get
                Return _startTimeUtc
            End Get
        End Property

        Public Function GetUpTimeSeconds() As Integer
            Return Math.Max(0, CInt((DateTime.UtcNow - _startTimeUtc).TotalSeconds))
        End Function

        Public Function CreateJob(targetPrinterName As String, jobName As String, user As String, documentFormat As String) As PrintJobRecord

            SyncLock _syncLock

                Dim rec As New PrintJobRecord()

                rec.IppJobId = _nextJobId
                _nextJobId += 1
                rec.TargetPrinterName = targetPrinterName
                rec.JobName = If(String.IsNullOrWhiteSpace(jobName), "IPP Job #" & rec.IppJobId.ToString(), jobName)
                rec.OriginatingUser = If(String.IsNullOrWhiteSpace(user), "network-client", user)
                rec.DocumentFormat = If(String.IsNullOrWhiteSpace(documentFormat), "application/octet-stream", documentFormat)
                rec.CreatedAtUtc = DateTime.UtcNow
                rec.TimeAtCreationSeconds = GetUpTimeSeconds()
                rec.IppState = 3 ' pending
                rec.StateReason = "job-incoming"

                Dim ext As String = If(rec.DocumentFormat.ToLowerInvariant().Contains("pdf"), ".pdf", ".raw")

                rec.SpoolFilePath = Path.Combine(_tempDir, String.Format("job_{0}{1}", rec.IppJobId, ext))

                _jobs(rec.IppJobId) = rec
                PruneOldJobsLocked()
                Return rec

            End SyncLock

        End Function

        Public Function SubmitDocument(ippJobId As Integer, data As Byte(), documentName As String, documentFormat As String, ByRef errMsg As String) As PrintJobRecord

            errMsg = String.Empty

            Dim rec As PrintJobRecord = Nothing
            Dim currentSettings As ServerSettings = Nothing

            SyncLock _syncLock

                If Not _jobs.TryGetValue(ippJobId, rec) Then
                    errMsg = "Job not found."
                    Return Nothing
                End If

                currentSettings = _settings

                If Not String.IsNullOrWhiteSpace(documentName) Then
                    rec.JobName = documentName
                End If

                If Not String.IsNullOrWhiteSpace(documentFormat) Then
                    rec.DocumentFormat = documentFormat
                End If

                rec.BytesReceived += If(data IsNot Nothing, data.Length, 0)

            End SyncLock

            If data Is Nothing OrElse data.Length = 0 Then

                SyncLock _syncLock
                    rec.IppState = 8 ' aborted
                    rec.StateReason = "document-access-error"
                    rec.ErrorMessage = "Empty document data received."
                    rec.CompletedAtUtc = DateTime.UtcNow
                End SyncLock

                errMsg = "Empty document data received."

                Return rec

            End If

            ' Print data is kept in memory and never written to disk by JobManager for physical printers.

            Dim dispatchRes As DispatchResult = PrintDispatcher.Dispatch(currentSettings, rec.TargetPrinterName, rec.JobName, rec.DocumentFormat, data, rec.SpoolFilePath)

            SyncLock _syncLock

                rec.DocumentSubmitted = True
                rec.DispatchMode = dispatchRes.ModeUsed
                rec.OutputPath = dispatchRes.OutputPath

                If dispatchRes.Success Then

                    rec.WindowsJobId = dispatchRes.WindowsJobId

                    If dispatchRes.UsedWindowsSpooler AndAlso dispatchRes.WindowsJobId > 0 Then
                        rec.IppState = 5 ' processing
                        rec.StateReason = "job-printing"
                    Else
                        ' GDI / External PDF / Microsoft Print to PDF completed synchronously
                        rec.IppState = 9 ' completed
                        rec.StateReason = "job-completed-successfully"
                        rec.CompletedAtUtc = DateTime.UtcNow
                    End If

                    rec.ErrorMessage = String.Empty
                    Logger.Info(String.Format("IPP Job #{0} -> {1} (WinJob #{2}, '{3}', {4} bytes, {5})",
                                              rec.IppJobId, dispatchRes.ModeUsed, rec.WindowsJobId, rec.JobName, data.Length, rec.DocumentFormat))
                Else

                    rec.IppState = 8 ' aborted
                    rec.StateReason = "aborted-by-system"
                    rec.ErrorMessage = dispatchRes.ErrorMessage
                    rec.CompletedAtUtc = DateTime.UtcNow

                    errMsg = dispatchRes.ErrorMessage
                    Logger.Error(String.Format("IPP Job #{0} failed via {1} for '{2}': {3}",
                                               rec.IppJobId, dispatchRes.ModeUsed, rec.TargetPrinterName, dispatchRes.ErrorMessage))
                End If

            End SyncLock

            CleanupTempFile(rec.SpoolFilePath)

            Return rec

        End Function

        Public Function GetJobAndRefresh(ippJobId As Integer) As PrintJobRecord

            Dim rec As PrintJobRecord = Nothing

            SyncLock _syncLock
                If Not _jobs.TryGetValue(ippJobId, rec) Then
                    Return Nothing
                End If
            End SyncLock

            RefreshFromSpooler(rec)

            Return rec

        End Function

        Public Function GetJobs(whichJobs As String, Optional limit As Integer = 50) As List(Of PrintJobRecord)

            Dim snapshot As New List(Of PrintJobRecord)()

            SyncLock _syncLock
                snapshot.AddRange(_jobs.Values)
            End SyncLock

            For Each rec As PrintJobRecord In snapshot
                RefreshFromSpooler(rec)
            Next

            Dim filter As String = If(whichJobs, "not-completed").Trim().ToLowerInvariant()
            Dim result As New List(Of PrintJobRecord)()

            For Each rec As PrintJobRecord In snapshot.OrderByDescending(Function(j) j.IppJobId)

                Dim isDone As Boolean = (rec.IppState >= 7) ' canceled, aborted, completed

                If filter = "completed" Then
                    If isDone Then result.Add(rec)
                ElseIf filter = "all" Then
                    result.Add(rec)
                Else
                    ' not-completed
                    If Not isDone Then result.Add(rec)
                End If

                If limit > 0 AndAlso result.Count >= limit Then
                    Exit For
                End If

            Next

            Return result

        End Function

        Public Function CancelJob(ippJobId As Integer, ByRef errMsg As String) As Boolean

            errMsg = String.Empty

            Dim rec As PrintJobRecord = Nothing

            SyncLock _syncLock

                If Not _jobs.TryGetValue(ippJobId, rec) Then
                    errMsg = "Job not found."
                    Return False
                End If

                If rec.IppState >= 7 Then
                    errMsg = "Job is already finished."
                    Return False
                End If

            End SyncLock

            If rec.WindowsJobId > 0 Then

                Dim cancelErr As String = String.Empty

                WinSpooler.CancelJob(rec.TargetPrinterName, rec.WindowsJobId, cancelErr)

                If cancelErr.Length > 0 Then
                    Logger.Warn(String.Format("WinSpooler cancel warning for Job #{0} (Win #{1}): {2}",
                                              rec.IppJobId, rec.WindowsJobId, cancelErr))
                End If

            End If

            SyncLock _syncLock
                rec.IppState = 7 ' canceled
                rec.StateReason = "job-canceled-by-user"
                rec.CompletedAtUtc = DateTime.UtcNow
            End SyncLock

            CleanupTempFile(rec.SpoolFilePath)
            Logger.Info(String.Format("IPP Job #{0} canceled.", rec.IppJobId))
            Return True

        End Function

        Private Sub RefreshFromSpooler(rec As PrintJobRecord)

            If rec Is Nothing OrElse rec.IppState >= 7 OrElse rec.WindowsJobId <= 0 Then
                Return
            End If

            Dim sp As SpoolerJobStatus = WinSpooler.GetJobStatus(rec.TargetPrinterName, rec.WindowsJobId)

            SyncLock _syncLock

                If rec.IppState >= 7 Then
                    Return
                End If

                If sp.Found Then
                    rec.IppState = sp.IppState
                    rec.StateReason = sp.IppStateReason
                    rec.TotalPages = Math.Max(rec.TotalPages, sp.TotalPages)
                    rec.ImpressionsCompleted = Math.Max(rec.ImpressionsCompleted, sp.PagesPrinted)

                    If rec.IppState >= 7 AndAlso Not rec.CompletedAtUtc.HasValue Then
                        rec.CompletedAtUtc = DateTime.UtcNow
                    End If

                Else
                    If rec.DocumentSubmitted Then

                        rec.IppState = 9 ' completed
                        rec.StateReason = "job-completed-successfully"

                        If rec.TotalPages > 0 AndAlso rec.ImpressionsCompleted = 0 Then
                            rec.ImpressionsCompleted = rec.TotalPages
                        End If

                        rec.CompletedAtUtc = DateTime.UtcNow

                    End If
                End If

            End SyncLock

        End Sub

        Private Sub CleanupTempFile(path As String)

            If String.IsNullOrWhiteSpace(path) Then Return

            Try
                If File.Exists(path) Then
                    File.Delete(path)
                End If
            Catch
            End Try

        End Sub

        Private Sub PruneOldJobsLocked()

            If _jobs.Count <= MaxHistoryJobs Then Return

            Dim toRemove As List(Of Integer) = _jobs.Values _
                .Where(Function(j) j.IppState >= 7) _
                .OrderBy(Function(j) j.IppJobId) _
                .Take(_jobs.Count - MaxHistoryJobs) _
                .Select(Function(j) j.IppJobId) _
                .ToList()

            For Each id As Integer In toRemove
                _jobs.Remove(id)
            Next

        End Sub

    End Class

End Namespace
