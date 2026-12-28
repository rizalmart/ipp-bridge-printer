Imports System.IO

Namespace IppServer

    Public Enum LogSeverity
        Debug = 0
        Info = 1
        Warn = 2
        [Error] = 3
    End Enum

    Public NotInheritable Class Logger

        Private Shared ReadOnly _syncLock As New Object()
        Private Shared _minLevel As LogSeverity = LogSeverity.Info
        Private Shared _logFile As String = String.Empty
        Private Shared _logToConsole As Boolean = True

        Private Sub New()
        End Sub

        Public Shared Sub Configure(level As String, logFile As String, logToConsole As Boolean)

            SyncLock _syncLock

                Select Case If(level, "INFO").Trim().ToUpperInvariant()
                    Case "DEBUG"
                        _minLevel = LogSeverity.Debug
                    Case "WARN", "WARNING"
                        _minLevel = LogSeverity.Warn
                    Case "ERROR"
                        _minLevel = LogSeverity.Error
                    Case Else
                        _minLevel = LogSeverity.Info
                End Select

                Dim rawLog As String = If(logFile, String.Empty).Trim()
                If rawLog.Length > 0 AndAlso Not Path.IsPathRooted(rawLog) Then
                    _logFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, rawLog)
                Else
                    _logFile = rawLog
                End If
                _logToConsole = logToConsole

            End SyncLock

        End Sub

        Public Shared Sub Debug(message As String)
            Write(LogSeverity.Debug, message)
        End Sub

        Public Shared Sub Info(message As String)
            Write(LogSeverity.Info, message)
        End Sub

        Public Shared Sub Warn(message As String)
            Write(LogSeverity.Warn, message)
        End Sub

        Public Shared Sub [Error](message As String, Optional ex As Exception = Nothing)
            If ex IsNot Nothing Then
                Write(LogSeverity.Error, message & " | " & ex.GetType().Name & ": " & ex.Message)
            Else
                Write(LogSeverity.Error, message)
            End If
        End Sub

        Private Shared Sub Write(severity As LogSeverity, message As String)

            SyncLock _syncLock

                If severity < _minLevel Then
                    Return
                End If

                Dim line As String = String.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}", DateTime.Now, severity.ToString().ToUpperInvariant(), message)

                If _logToConsole Then
                    Console.WriteLine(line)
                End If

                If _logFile.Length > 0 Then
                    Try
                        File.AppendAllText(_logFile, line & Environment.NewLine, Encoding.UTF8)
                    Catch
                        ' Ignore file logging errors so server keeps running
                    End Try
                End If

            End SyncLock

        End Sub

    End Class

End Namespace
