Imports System.Drawing
Imports System.Drawing.Printing
Imports System.IO

Namespace IppServer

    Public Class DispatchResult
        Public Property Success As Boolean = False
        Public Property UsedWindowsSpooler As Boolean = False
        Public Property WindowsJobId As Integer = 0
        Public Property ModeUsed As String = String.Empty
        Public Property OutputPath As String = String.Empty
        Public Property ErrorMessage As String = String.Empty
    End Class

    Public NotInheritable Class PrintDispatcher

        Private Sub New()
        End Sub

        Public Shared Function Dispatch(settings As ServerSettings, targetPrinterName As String, jobName As String, documentFormat As String, data As Byte(), spoolFilePath As String) As DispatchResult

            Dim result As New DispatchResult()

            If data Is Nothing OrElse data.Length = 0 Then
                result.ErrorMessage = "Print job data is empty."
                Return result
            End If

            Dim fmt As String = If(documentFormat, String.Empty).Trim().ToLowerInvariant()
            Dim mode As String = If(settings.PrintMode, "Auto").Trim().ToLowerInvariant()

            ' Detect actual content type by magic bytes when client sends octet-stream
            If fmt = "application/octet-stream" OrElse fmt.Length = 0 Then
                fmt = SniffContentType(data)
            End If

            Logger.Info(String.Format("Dispatching job '{0}': printer='{1}', format='{2}', bytes={3}, mode='{4}'",
                                      jobName, targetPrinterName, fmt, data.Length, settings.PrintMode))

            ' Force RAW only when explicitly configured
            If mode = "raw" Then
                Return DispatchRaw(targetPrinterName, jobName, data)
            End If

            Dim useDotMatrix As Boolean = (mode = "dotmatrix") OrElse
                                          (mode = "auto" AndAlso settings.DotMatrixAutoDetect AndAlso IsDotMatrixPrinter(targetPrinterName))

            Dim isPdfTestPrinter As Boolean = IsMicrosoftPrintToPdf(targetPrinterName) AndAlso settings.AutoSaveForMicrosoftPdf
            Dim gsAvailable As Boolean = settings.NormalizeWithGhostscript AndAlso DetectPdfToolPath(settings.PdfPrintTool).Length > 0

            ' Dot matrix printers with explicit RAW/ESC-P mode
            If mode = "dotmatrix" Then
                If fmt = "text/plain" AndAlso Not (isPdfTestPrinter AndAlso gsAvailable) Then
                    Return DispatchTextViaEscP(settings, targetPrinterName, jobName, data)
                ElseIf fmt = "application/octet-stream" Then
                    Return DispatchRaw(targetPrinterName, jobName, data)
                End If
            End If

            ' Images:
            '   - Physical printer (zero disk write): stream directly via in-memory GDI PrintDocument
            '   - Microsoft Print to PDF test printer: wrap as PDF -> Ghostscript normalize -> save output PDF
            If fmt = "image/jpeg" OrElse fmt = "image/jpg" OrElse fmt = "image/png" OrElse fmt = "image/bmp" OrElse fmt = "image/gif" Then

                If isPdfTestPrinter AndAlso gsAvailable Then

                    Dim imgPdfBytes() As Byte = ConvertImageToPdfBytes(data)

                    If imgPdfBytes IsNot Nothing AndAlso imgPdfBytes.Length > 0 Then
                        Return DispatchWrappedPdf(settings, targetPrinterName, jobName, imgPdfBytes, spoolFilePath & ".img.pdf")
                    End If

                End If

                Return DispatchImageViaGdi(settings, targetPrinterName, jobName, data)

            End If

            ' Plain text:
            '   - Dot matrix (when not test PDF): fast native ESC/P RAW in memory
            '   - Physical printer (zero disk write): stream directly via in-memory GDI PrintDocument
            '   - Microsoft Print to PDF test printer: wrap as PDF -> Ghostscript normalize -> save output PDF
            If fmt = "text/plain" Then

                If useDotMatrix AndAlso Not isPdfTestPrinter Then
                    Return DispatchTextViaEscP(settings, targetPrinterName, jobName, data)
                End If

                If isPdfTestPrinter AndAlso gsAvailable Then

                    Dim textPdfBytes() As Byte = ConvertTextToPdfBytes(data)

                    If textPdfBytes IsNot Nothing AndAlso textPdfBytes.Length > 0 Then
                        Return DispatchWrappedPdf(settings, targetPrinterName, jobName, textPdfBytes, spoolFilePath & ".txt.pdf")
                    End If

                End If

                Return DispatchTextViaGdi(settings, targetPrinterName, jobName, data)

            End If

            ' PWG Raster (IPP Everywhere) and Apple Raster (AirPrint / macOS) fallback:
            ' Decoded purely in memory and printed directly via GDI PrintDocument.
            If fmt = "image/pwg-raster" OrElse PwgUrfDecoder.IsPwgRaster(data) Then
                Return DispatchRasterViaGdi(settings, targetPrinterName, jobName, data, False)
            End If

            If fmt = "image/urf" OrElse PwgUrfDecoder.IsAppleUrf(data) Then
                Return DispatchRasterViaGdi(settings, targetPrinterName, jobName, data, True)
            End If

            ' PDF and PostScript:
            '   - Physical printer: single-pass Ghostscript mswinpr2 via stdin (no disk write when AllowTempFileForGhostscript=false)
            '   - Microsoft Print to PDF: Ghostscript pdfwrite normalize -> save to output_pdfs
            If fmt = "application/pdf" OrElse fmt = "application/postscript" Then
                Return DispatchPdf(settings, targetPrinterName, jobName, data, spoolFilePath)
            End If

            ' If the data is PCL / PostScript / ESC/P or unknown and mode is Auto/DotMatrix, fall back to RAW passthrough
            If mode = "auto" OrElse mode = "dotmatrix" Then
                Return DispatchRaw(targetPrinterName, jobName, data)
            End If

            result.ErrorMessage = String.Format("Unsupported document format '{0}' for PrintMode='{1}'.", fmt, settings.PrintMode)

            Return result

        End Function

        Public Shared Function IsDotMatrixPrinter(printerName As String) As Boolean

            If String.IsNullOrWhiteSpace(printerName) Then Return False

            Dim upper As String = printerName.ToUpperInvariant()
            Dim markers() As String = New String() {
                "LX-", "LQ-", "FX-", "DFX-", "EX-", "MX-",
                "ESC/P", "ESCP", "DOT MATRIX", "DOTMATRIX",
                "GENERIC / TEXT ONLY", "TEXT ONLY",
                "OKIDATA", "MICROLINE", "PANASONIC KX-P"
            }

            For Each m As String In markers
                If upper.Contains(m) Then
                    Return True
                End If
            Next

            Return False

        End Function

        Public Shared Function DetectPdfToolPath(configuredPath As String) As String

            If Not String.IsNullOrWhiteSpace(configuredPath) AndAlso Not configuredPath.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase) Then

                Dim explicitPath As String = configuredPath.Trim().Trim(""""c)

                If File.Exists(explicitPath) Then
                    Return explicitPath
                End If

                Return String.Empty

            End If

            Dim baseDir As String = AppDomain.CurrentDomain.BaseDirectory
            Dim candidates As New List(Of String)()

            ' 1. Local app folder / tools folder (Ghostscript portable or copied binary)
            candidates.Add(Path.Combine(baseDir, "gswin64c.exe"))
            candidates.Add(Path.Combine(baseDir, "gswin32c.exe"))
            candidates.Add(Path.Combine(baseDir, "tools\gswin64c.exe"))
            candidates.Add(Path.Combine(baseDir, "tools\gswin32c.exe"))

            ' 2. Standard Ghostscript installation folders (pick newest version first)
            Dim gsRoots() As String = New String() {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "gs"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "gs")
            }

            For Each rootDir As String In gsRoots
                Try
                    If Not String.IsNullOrWhiteSpace(rootDir) AndAlso Directory.Exists(rootDir) Then

                        Dim versionDirs() As String = Directory.GetDirectories(rootDir, "gs*")

                        Array.Sort(versionDirs)
                        Array.Reverse(versionDirs)

                        For Each vDir As String In versionDirs
                            candidates.Add(Path.Combine(vDir, "bin\gswin64c.exe"))
                            candidates.Add(Path.Combine(vDir, "bin\gswin32c.exe"))
                        Next

                    End If
                Catch
                End Try
            Next

            ' 3. System PATH lookup for Ghostscript
            Dim pathEnv As String = Environment.GetEnvironmentVariable("PATH")

            If Not String.IsNullOrWhiteSpace(pathEnv) Then
                For Each dirEntry As String In pathEnv.Split(";"c)

                    Dim trimmed As String = dirEntry.Trim().Trim(""""c)

                    If trimmed.Length > 0 Then
                        candidates.Add(Path.Combine(trimmed, "gswin64c.exe"))
                        candidates.Add(Path.Combine(trimmed, "gswin32c.exe"))
                    End If

                Next
            End If

            For Each c As String In candidates
                If Not String.IsNullOrWhiteSpace(c) AndAlso File.Exists(c) Then
                    Return c
                End If
            Next

            Return String.Empty

        End Function


        Private Shared Function IsAcceptedExitCode(exitCode As Integer, acceptedCsv As String) As Boolean

            If String.IsNullOrWhiteSpace(acceptedCsv) Then
                Return exitCode = 0
            End If

            Dim parts() As String = acceptedCsv.Split(","c)

            For Each p As String In parts

                Dim parsed As Integer

                If Integer.TryParse(p.Trim(), parsed) AndAlso parsed = exitCode Then
                    Return True
                End If

            Next

            Return False

        End Function

        Private Shared Function IsMicrosoftPrintToPdf(printerName As String) As Boolean

            If String.IsNullOrWhiteSpace(printerName) Then Return False

            Dim upper As String = printerName.ToUpperInvariant()
            Dim markers() As String = New String() {
                "Print to PDF", " PDF", "PDF Creator", "PDF Printer",
                "PDF Writer", "PDF Driver", "PDF Converter", "PDF24", "PrimoPDF",
                "Nuance PDF", "Kofax PDF", "PDF-XChange", "novaPDF", "7-PDF",
                "PDFill", "PDF redirect", "pdfFactory", "PDF Solutions Printer",
                "Bluebeam PDF", "deskPDF", "PDF4Free", "doPDF", "PDFCreator"
            }

            For Each m As String In markers
                If upper.Contains(m.ToUpperInvariant) Then
                    Return True
                End If
            Next

            Return False

        End Function

        Private Shared Function BuildPdfOutputFile(settings As ServerSettings, jobName As String) As String

            Dim outDir As String = If(String.IsNullOrWhiteSpace(settings.PdfOutputDir), "output_pdfs", settings.PdfOutputDir.Trim())

            If Not Path.IsPathRooted(outDir) Then
                outDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, outDir)
            End If

            If Not Directory.Exists(outDir) Then
                Directory.CreateDirectory(outDir)
            End If

            Dim safeName As String = SanitizeFileName(If(String.IsNullOrWhiteSpace(jobName), "ipp_job", jobName))

            If safeName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) Then
                safeName = safeName.Substring(0, safeName.Length - 4)
            End If

            Return Path.Combine(outDir, String.Format("{0}_{1:yyyyMMdd_HHmmss_fff}.pdf", safeName, DateTime.Now))

        End Function

        Private Shared Function SanitizeFileName(name As String) As String

            Dim invalid() As Char = Path.GetInvalidFileNameChars()
            Dim sb As New StringBuilder()

            For Each ch As Char In name
                If Array.IndexOf(invalid, ch) >= 0 Then
                    sb.Append("_"c)
                Else
                    sb.Append(ch)
                End If
            Next

            Dim cleaned As String = sb.ToString().Trim()

            If cleaned.Length = 0 Then Return "ipp_job"
            If cleaned.Length > 80 Then cleaned = cleaned.Substring(0, 80)

            Return cleaned

        End Function

        Private Shared Function SniffContentType(data As Byte()) As String

            If data.Length >= 4 Then

                ' %PDF
                If data(0) = &H25 AndAlso data(1) = &H50 AndAlso data(2) = &H44 AndAlso data(3) = &H46 Then
                    Return "application/pdf"
                End If

                ' JPEG FF D8 FF
                If data(0) = &HFF AndAlso data(1) = &HD8 AndAlso data(2) = &HFF Then
                    Return "image/jpeg"
                End If

                ' PNG 89 50 4E 47
                If data(0) = &H89 AndAlso data(1) = &H50 AndAlso data(2) = &H4E AndAlso data(3) = &H47 Then
                    Return "image/png"
                End If

                ' GIF
                If data(0) = &H47 AndAlso data(1) = &H49 AndAlso data(2) = &H46 Then
                    Return "image/gif"
                End If

                ' BMP
                If data(0) = &H42 AndAlso data(1) = &H4D Then
                    Return "image/bmp"
                End If

                ' %!PS
                If data(0) = &H25 AndAlso data(1) = &H21 AndAlso data(2) = &H50 AndAlso data(3) = &H53 Then
                    Return "application/postscript"
                End If

                ' RaS2 (PWG Raster)
                If PwgUrfDecoder.IsPwgRaster(data) Then
                    Return "image/pwg-raster"
                End If

                ' UNIRAST\0 (Apple Raster / URF)
                If PwgUrfDecoder.IsAppleUrf(data) Then
                    Return "image/urf"
                End If

                ' ESC @ (Epson ESC/P initialize) -> raw stream
                If data(0) = &H1B AndAlso data(1) = &H40 Then
                    Return "application/octet-stream"
                End If

            End If

            Return "application/octet-stream"

        End Function

        Private Shared Function DispatchRaw(targetPrinterName As String, jobName As String, data As Byte()) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = "RAW"

            Dim winJobId As Integer = 0
            Dim err As String = String.Empty

            If WinSpooler.SendRawData(targetPrinterName, jobName, data, winJobId, err) Then
                res.Success = True
                res.UsedWindowsSpooler = True
                res.WindowsJobId = winJobId
            Else
                res.Success = False
                res.ErrorMessage = err
            End If

            Return res

        End Function

        Private Shared Function DispatchTextViaEscP(settings As ServerSettings, targetPrinterName As String, jobName As String, data As Byte()) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = "DotMatrix-ESC/P"

            Using ms As New MemoryStream()

                If settings.DotMatrixEnableEscP Then

                    ' ESC @ -> Initialize Epson ESC/P printer
                    ms.WriteByte(&H1B)
                    ms.WriteByte(&H40)

                    ' ESC x 0 (Draft) or ESC x 1 (NLQ / Roman)
                    ms.WriteByte(&H1B)
                    ms.WriteByte(&H78)

                    If String.Equals(settings.DotMatrixQuality, "nlq", StringComparison.OrdinalIgnoreCase) Then
                        ms.WriteByte(1)
                    Else
                        ms.WriteByte(0)
                    End If

                    ' Condensed mode: SI (0x0F) on / DC2 (0x12) off
                    If settings.DotMatrixCondensed Then
                        ms.WriteByte(&HF)
                    Else
                        ms.WriteByte(&H12)
                    End If

                End If

                If settings.DotMatrixNormalizeCrLf Then

                    Dim text As String = Encoding.UTF8.GetString(data)
                    text = text.Replace(vbCrLf, vbLf).Replace(vbCr, vbLf).Replace(vbLf, vbCrLf)

                    Dim normBytes() As Byte = Encoding.ASCII.GetBytes(text)
                    ms.Write(normBytes, 0, normBytes.Length)

                Else
                    ms.Write(data, 0, data.Length)
                End If

                If settings.DotMatrixFormFeed Then
                    ' FF (0x0C) -> Eject page / advance to next form
                    ms.WriteByte(&HC)
                End If

                Dim payload() As Byte = ms.ToArray()
                Dim winJobId As Integer = 0
                Dim err As String = String.Empty

                If WinSpooler.SendRawData(targetPrinterName, jobName, payload, winJobId, err) Then
                    res.Success = True
                    res.UsedWindowsSpooler = True
                    res.WindowsJobId = winJobId
                Else
                    res.Success = False
                    res.ErrorMessage = err
                End If

            End Using

            Return res

        End Function

        Private Shared Function DispatchPdf(settings As ServerSettings, targetPrinterName As String, jobName As String, data As Byte(), spoolFilePath As String) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = "Ghostscript"

            Dim toolPath As String = DetectPdfToolPath(settings.PdfPrintTool)
            Dim isPdfTestPrinter As Boolean = IsMicrosoftPrintToPdf(targetPrinterName) AndAlso settings.AutoSaveForMicrosoftPdf

            ' Physical printer fast path: ZERO disk writes, single-pass Ghostscript mswinpr2 via stdin ("-")
            If Not isPdfTestPrinter AndAlso Not settings.AllowTempFileForGhostscript Then

                If toolPath.Length = 0 Then

                    res.Success = False
                    res.ErrorMessage = "Ghostscript not found. Install Ghostscript (gswin64c.exe / gswin32c.exe) or set [Rendering] PdfPrintTool in ippserver.ini."

                    Logger.Error(res.ErrorMessage)
                    Return res

                End If

                Try

                    Dim stdinArgs As String = BuildGhostscriptStdinArgs(settings, targetPrinterName)

                    Logger.Info(String.Format("Streaming job to Ghostscript via stdin (zero disk write): ""{0}"" {1}", toolPath, stdinArgs))

                    Dim runErr As String = String.Empty
                    Dim exitCode As Integer = 0

                    If Not RunExternalToolWithStdin(toolPath, stdinArgs, data, settings.PdfPrintTimeoutSeconds, settings.PdfPrintSuccessExitCodes, exitCode, runErr) Then
                        If exitCode <> 0 And exitCode > 1 Then
                            res.ErrorMessage = runErr
                            Return res
                        End If
                    End If

                    res.Success = True
                    res.ModeUsed = "Ghostscript-Stream"

                    Return res

                Catch ex As Exception
                    res.Success = False
                    res.ErrorMessage = "Ghostscript stdin stream failed: " & ex.Message
                    Return res
                End Try

            End If

            ' Disk-backed path (used for Microsoft Print to PDF test output or when AllowTempFileForGhostscript=true)
            Dim normalizedPath As String = String.Empty
            Dim createdInputTemp As Boolean = False

            Try
                If Not File.Exists(spoolFilePath) Then

                    File.WriteAllBytes(spoolFilePath, data)

                    createdInputTemp = True

                End If

                Dim printInputPath As String = Path.GetFullPath(spoolFilePath)

                If settings.NormalizeWithGhostscript AndAlso toolPath.Length > 0 Then

                    normalizedPath = spoolFilePath & ".norm.pdf"

                    Dim normErr As String = String.Empty

                    If NormalizePdfWithGhostscript(settings, toolPath, printInputPath, Path.GetFullPath(normalizedPath), normErr) Then
                        printInputPath = Path.GetFullPath(normalizedPath)
                        res.ModeUsed = "Ghostscript-Normalized"
                    Else
                        Logger.Warn("Ghostscript normalization skipped (falling back to original PDF): " & normErr)
                    End If

                End If

                If isPdfTestPrinter Then

                    Dim outputPdf As String = BuildPdfOutputFile(settings, jobName)

                    File.Copy(printInputPath, outputPdf, True)

                    res.Success = True
                    res.ModeUsed = If(normalizedPath.Length > 0 AndAlso File.Exists(normalizedPath), "MicrosoftPdfAutoSave-Normalized", "MicrosoftPdfAutoSave")
                    res.OutputPath = outputPdf

                    Logger.Info("Microsoft Print to PDF test mode: saved job to '" & outputPdf & "'")

                    Return res

                End If

                If toolPath.Length = 0 Then

                    res.Success = False
                    res.ErrorMessage = "Ghostscript not found. Install Ghostscript (gswin64c.exe / gswin32c.exe) or set [Rendering] PdfPrintTool in ippserver.ini."

                    Logger.Error(res.ErrorMessage)

                    Return res

                End If

                Dim argTemplate As String = settings.PdfPrintArgs

                If String.IsNullOrWhiteSpace(argTemplate) Then
                    argTemplate = "-q -dQUIET -dPrinted -dBATCH -dNOPAUSE -dNOSAFER -dNoCancel -sDEVICE=mswinpr2 -sOutputFile=""%printer%{printer}"" ""{file}"""
                End If

                Dim args As String = argTemplate.Replace("{printer}", targetPrinterName).Replace("{file}", printInputPath)

                Logger.Info(String.Format("Launching Ghostscript: ""{0}"" {1}", toolPath, args))

                Dim runErr As String = String.Empty
                Dim exitCode As Integer = 0

                If Not RunExternalTool(toolPath, args, settings.PdfPrintTimeoutSeconds, settings.PdfPrintSuccessExitCodes, exitCode, runErr) Then
                    res.ErrorMessage = runErr
                    Return res
                End If

                res.Success = True

                Return res

            Catch ex As Exception
                res.Success = False
                res.ErrorMessage = "Ghostscript dispatch failed: " & ex.Message
                Return res
            Finally

                If normalizedPath.Length > 0 Then
                    Try
                        If File.Exists(normalizedPath) Then File.Delete(normalizedPath)
                    Catch
                    End Try
                End If

                If createdInputTemp Then
                    Try
                        If File.Exists(spoolFilePath) Then File.Delete(spoolFilePath)
                    Catch
                    End Try
                End If

            End Try

        End Function

        Private Shared Function BuildGhostscriptStdinArgs(settings As ServerSettings, targetPrinterName As String) As String

            Dim sb As New StringBuilder()

            sb.Append("-q -dQUIET -dPrinted -dBATCH -dNOPAUSE -dNOSAFER -dNoCancel -sDEVICE=mswinpr2 ")

            If settings.NormalizeResolutionDpi > 0 Then
                sb.AppendFormat("-r{0} ", settings.NormalizeResolutionDpi)
            End If

            If Not String.IsNullOrWhiteSpace(settings.NormalizePaperSize) Then
                sb.AppendFormat("-sPAPERSIZE={0} ", settings.NormalizePaperSize.Trim().ToLowerInvariant())
            End If

            If settings.NormalizeFitPage Then
                sb.Append("-dPDFFitPage ")
            End If

            sb.AppendFormat("-sOutputFile=""%printer%{0}"" -", targetPrinterName)

            Return sb.ToString()

        End Function

        Private Shared Function RunExternalToolWithStdin(exePath As String, args As String, inputData As Byte(), timeoutSeconds As Integer, acceptedExitCodes As String, ByRef exitCode As Integer, ByRef errorMessage As String) As Boolean

            exitCode = -1
            errorMessage = String.Empty

            Dim psi As New ProcessStartInfo()

            psi.FileName = exePath
            psi.Arguments = args
            psi.UseShellExecute = False
            psi.CreateNoWindow = True
            psi.RedirectStandardInput = True
            psi.RedirectStandardOutput = True
            psi.RedirectStandardError = True
            psi.WindowStyle = ProcessWindowStyle.Hidden

            Dim outBuf As New StringBuilder()
            Dim errBuf As New StringBuilder()

            Using proc As Process = Process.Start(psi)

                If proc Is Nothing Then
                    errorMessage = "Failed to start external tool: " & exePath
                    Return False
                End If

                AddHandler proc.OutputDataReceived, Sub(s As Object, e As DataReceivedEventArgs)
                                                        If e.Data IsNot Nothing Then
                                                            SyncLock outBuf
                                                                outBuf.AppendLine(e.Data)
                                                            End SyncLock
                                                        End If
                                                    End Sub
                AddHandler proc.ErrorDataReceived, Sub(s As Object, e As DataReceivedEventArgs)
                                                       If e.Data IsNot Nothing Then
                                                           SyncLock errBuf
                                                               errBuf.AppendLine(e.Data)
                                                           End SyncLock
                                                       End If
                                                   End Sub
                proc.BeginOutputReadLine()
                proc.BeginErrorReadLine()

                Try
                    If inputData IsNot Nothing AndAlso inputData.Length > 0 Then

                        Dim offset As Integer = 0

                        While offset < inputData.Length
                            Dim chunk As Integer = Math.Min(16384, inputData.Length - offset)
                            proc.StandardInput.BaseStream.Write(inputData, offset, chunk)
                            offset += chunk
                        End While

                        proc.StandardInput.BaseStream.Flush()

                    End If
                Catch ioEx As IOException
                    ' Child process may have exited early with an error; keep reading stderr below.
                    Logger.Debug("stdin pipe closed early: " & ioEx.Message)
                Finally
                    Try
                        proc.StandardInput.Close()
                    Catch
                    End Try
                End Try

                Dim timeoutMs As Integer = Math.Max(15, timeoutSeconds) * 1000

                If Not proc.WaitForExit(timeoutMs) Then

                    Try
                        proc.Kill()
                    Catch
                    End Try

                    errorMessage = String.Format("External tool timed out after {0}s.", timeoutSeconds)

                    Return False

                End If

                proc.WaitForExit()

                exitCode = proc.ExitCode

                Dim stdOut As String
                Dim stdErr As String

                SyncLock outBuf
                    stdOut = outBuf.ToString().Trim()
                End SyncLock

                SyncLock errBuf
                    stdErr = errBuf.ToString().Trim()
                End SyncLock

                If Not IsAcceptedExitCode(exitCode, acceptedExitCodes) Then

                    Dim detail As String = String.Format("External tool exited with code {0}.", exitCode)

                    If stdErr.Length > 0 Then
                        detail &= " stderr: " & stdErr
                    ElseIf stdOut.Length > 0 Then
                        detail &= " stdout: " & stdOut
                    End If

                    errorMessage = detail

                    Return False

                End If

                If exitCode <> 0 Then
                    Logger.Warn(String.Format("External tool exited with code {0}, treated as success per PdfPrintSuccessExitCodes.", exitCode))
                End If

                Return True

            End Using

        End Function

        Private Shared Function NormalizePdfWithGhostscript(settings As ServerSettings, gsPath As String, inputPdf As String, outputPdf As String, ByRef errorMessage As String) As Boolean

            errorMessage = String.Empty

            Dim compat As String = If(String.IsNullOrWhiteSpace(settings.NormalizePdfCompatibility), "1.4", settings.NormalizePdfCompatibility.Trim())
            Dim sb As New StringBuilder()

            sb.Append("-q -dQUIET -dBATCH -dNOPAUSE -dNOSAFER -dNoCancel -sDEVICE=pdfwrite ")
            sb.AppendFormat("-dCompatibilityLevel={0} ", compat)
            sb.Append("-dPDFSETTINGS=/printer -dAutoRotatePages=/PageByPage ")

            If settings.NormalizeResolutionDpi > 0 Then
                sb.AppendFormat("-r{0} ", settings.NormalizeResolutionDpi)
            End If

            If Not String.IsNullOrWhiteSpace(settings.NormalizePaperSize) Then

                sb.AppendFormat("-sPAPERSIZE={0} ", settings.NormalizePaperSize.Trim().ToLowerInvariant())

                If settings.NormalizeFitPage Then
                    sb.Append("-dPDFFitPage ")
                End If

            ElseIf settings.NormalizeFitPage Then
                sb.Append("-dPDFFitPage ")
            End If

            sb.AppendFormat("-sOutputFile=""{0}"" ""{1}""", outputPdf, inputPdf)

            Logger.Debug(String.Format("Normalizing PDF via Ghostscript: ""{0}"" {1}", gsPath, sb.ToString()))

            Dim exitCode As Integer = 0

            If Not RunExternalTool(gsPath, sb.ToString(), settings.PdfPrintTimeoutSeconds, "0", exitCode, errorMessage) Then
                Return False
            End If

            Return File.Exists(outputPdf) AndAlso New FileInfo(outputPdf).Length > 0

        End Function

        Private Shared Function RunExternalTool(exePath As String, args As String, timeoutSeconds As Integer, acceptedExitCodes As String, ByRef exitCode As Integer, ByRef errorMessage As String) As Boolean

            exitCode = -1
            errorMessage = String.Empty

            Dim psi As New ProcessStartInfo()

            psi.FileName = exePath
            psi.Arguments = args
            psi.UseShellExecute = False
            psi.CreateNoWindow = True
            psi.RedirectStandardOutput = True
            psi.RedirectStandardError = True
            psi.WindowStyle = ProcessWindowStyle.Hidden

            Using proc As Process = Process.Start(psi)

                If proc Is Nothing Then
                    errorMessage = "Failed to start external tool: " & exePath
                    Return False
                End If

                Dim timeoutMs As Integer = Math.Max(15, timeoutSeconds) * 1000

                If Not proc.WaitForExit(timeoutMs) Then

                    Try
                        proc.Kill()
                    Catch
                    End Try

                    errorMessage = String.Format("External tool timed out after {0}s.", timeoutSeconds)

                    Return False

                End If

                exitCode = proc.ExitCode

                Dim stdOut As String = proc.StandardOutput.ReadToEnd().Trim()
                Dim stdErr As String = proc.StandardError.ReadToEnd().Trim()

                If Not IsAcceptedExitCode(exitCode, acceptedExitCodes) Then

                    Dim detail As String = String.Format("External tool exited with code {0}.", exitCode)

                    If stdErr.Length > 0 Then
                        detail &= " stderr: " & stdErr
                    ElseIf stdOut.Length > 0 Then
                        detail &= " stdout: " & stdOut
                    End If

                    errorMessage = detail

                    Return False

                End If

                If exitCode <> 0 Then
                    Logger.Warn(String.Format("External tool exited with code {0}, treated as success per PdfPrintSuccessExitCodes.", exitCode))
                End If

                Return True

            End Using

        End Function


        Private Shared Function DispatchWrappedPdf(settings As ServerSettings, targetPrinterName As String, jobName As String, pdfBytes As Byte(), tempPdfPath As String) As DispatchResult

            Try
                File.WriteAllBytes(tempPdfPath, pdfBytes)
                Return DispatchPdf(settings, targetPrinterName, jobName, pdfBytes, tempPdfPath)
            Finally
                Try
                    If File.Exists(tempPdfPath) Then File.Delete(tempPdfPath)
                Catch
                End Try
            End Try

        End Function

        ' Pure VB.NET wrapper converting UTF-8/ASCII plain text into a paginated Courier PDF for Ghostscript normalization.
        Private Shared Function ConvertTextToPdfBytes(textData As Byte()) As Byte()
            Try
                Dim text As String = Encoding.UTF8.GetString(textData)

                text = text.Replace(vbCrLf, vbLf).Replace(vbCr, vbLf)

                Dim rawLines() As String = text.Split(New Char() {ChrW(10)})

                ' Wrap long lines at ~90 characters for Courier 9pt on A4/Letter portrait
                Const maxChars As Integer = 90
                Dim wrapped As New List(Of String)()

                For Each rl As String In rawLines

                    Dim line As String = rl

                    If line.Length = 0 Then
                        wrapped.Add(String.Empty)
                    Else

                        While line.Length > maxChars
                            wrapped.Add(line.Substring(0, maxChars))
                            line = line.Substring(maxChars)
                        End While

                        wrapped.Add(line)

                    End If

                Next

                Const linesPerPage As Integer = 64
                Dim pages As New List(Of List(Of String))()
                Dim idx As Integer = 0

                While idx < wrapped.Count

                    Dim count As Integer = Math.Min(linesPerPage, wrapped.Count - idx)

                    pages.Add(wrapped.GetRange(idx, count))
                    idx += count

                End While

                If pages.Count = 0 Then
                    pages.Add(New List(Of String)())
                End If

                Dim pdf As New MemoryStream()
                Dim offsets As New List(Of Long)()
                Dim writeAscii As Action(Of String) = Sub(s As String)
                                                          Dim b() As Byte = Encoding.ASCII.GetBytes(s)
                                                          pdf.Write(b, 0, b.Length)
                                                      End Sub

                writeAscii("%PDF-1.4" & vbLf)

                ' Obj 1: Catalog
                offsets.Add(pdf.Position)
                writeAscii("1 0 obj" & vbLf & "<< /Type /Catalog /Pages 2 0 R >>" & vbLf & "endobj" & vbLf)

                ' Reserve object numbers: 2=Pages, 3=Font, then 2 objects per page (Page, Content)
                Dim kids As New List(Of String)()

                For p As Integer = 0 To pages.Count - 1
                    kids.Add((4 + p * 2).ToString() & " 0 R")
                Next

                ' Obj 2: Pages
                offsets.Add(pdf.Position)
                writeAscii("2 0 obj" & vbLf & "<< /Type /Pages /Kids [" & String.Join(" ", kids.ToArray()) & "] /Count " & pages.Count.ToString() & " >>" & vbLf & "endobj" & vbLf)

                ' Obj 3: Courier Type1 Font
                offsets.Add(pdf.Position)
                writeAscii("3 0 obj" & vbLf & "<< /Type /Font /Subtype /Type1 /BaseFont /Courier >>" & vbLf & "endobj" & vbLf)

                For p As Integer = 0 To pages.Count - 1

                    Dim pageObjNum As Integer = 4 + p * 2
                    Dim contentObjNum As Integer = pageObjNum + 1

                    Dim cs As New StringBuilder()

                    cs.Append("BT /F1 9 Tf 36 806 Td 12 TL" & vbLf)

                    For Each line As String In pages(p)

                        Dim escaped As String = line.Replace("", "\").Replace("(", "\(").Replace(")", "\)")

                        cs.Append("(" & escaped & ") Tj T*" & vbLf)

                    Next

                    cs.Append("ET" & vbLf)

                    Dim contentBytes() As Byte = Encoding.ASCII.GetBytes(cs.ToString())

                    ' Page object (A4 595 x 842 pt)
                    offsets.Add(pdf.Position)
                    writeAscii(String.Format("{0} 0 obj" & vbLf & "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 3 0 R >> >> /MediaBox [0 0 595 842] /Contents {1} 0 R >>" & vbLf & "endobj" & vbLf,
                                             pageObjNum, contentObjNum))

                    ' Content object
                    offsets.Add(pdf.Position)
                    writeAscii(String.Format("{0} 0 obj" & vbLf & "<< /Length {1} >>" & vbLf & "stream" & vbLf, contentObjNum, contentBytes.Length))
                    pdf.Write(contentBytes, 0, contentBytes.Length)
                    writeAscii("endstream" & vbLf & "endobj" & vbLf)

                Next

                Dim xrefPos As Long = pdf.Position

                writeAscii(String.Format("xref" & vbLf & "0 {0}" & vbLf & "0000000000 65535 f " & vbLf, offsets.Count + 1))

                For Each off As Long In offsets
                    writeAscii(String.Format("{0:0000000000} 00000 n " & vbLf, off))
                Next

                writeAscii(String.Format("trailer" & vbLf & "<< /Size {0} /Root 1 0 R >>" & vbLf & "startxref" & vbLf & "{1}" & vbLf & "%%EOF" & vbLf,
                                         offsets.Count + 1, xrefPos))
                Return pdf.ToArray()

            Catch ex As Exception
                Logger.Warn("Could not wrap text as PDF for Ghostscript normalization: " & ex.Message)
                Return Nothing
            End Try

        End Function

        ' Pure VB.NET wrapper converting JPEG/PNG/BMP/GIF into a single-page PDF so Ghostscript can normalize it too.
        Private Shared Function ConvertImageToPdfBytes(imageData As Byte()) As Byte()

            Try
                Using inputMs As New MemoryStream(imageData)
                    Using img As Image = Image.FromStream(inputMs)

                        Dim jpegBytes() As Byte

                        Using jpegMs As New MemoryStream()
                            img.Save(jpegMs, System.Drawing.Imaging.ImageFormat.Jpeg)
                            jpegBytes = jpegMs.ToArray()
                        End Using

                        ' Compute page size in PDF points (72 pt/in), preserving aspect ratio using image DPI (fallback 96)
                        Dim dpiX As Double = If(img.HorizontalResolution > 10.0F, CDbl(img.HorizontalResolution), 96.0)
                        Dim dpiY As Double = If(img.VerticalResolution > 10.0F, CDbl(img.VerticalResolution), 96.0)
                        Dim pageW As Double = (img.Width / dpiX) * 72.0
                        Dim pageH As Double = (img.Height / dpiY) * 72.0

                        Dim pdf As New MemoryStream()
                        Dim offsets As New List(Of Long)()
                        Dim writeAscii As Action(Of String) = Sub(s As String)
                                                                  Dim b() As Byte = Encoding.ASCII.GetBytes(s)
                                                                  pdf.Write(b, 0, b.Length)
                                                              End Sub

                        writeAscii("%PDF-1.4" & vbLf)

                        ' Obj 1: Catalog
                        offsets.Add(pdf.Position)
                        writeAscii("1 0 obj" & vbLf & "<< /Type /Catalog /Pages 2 0 R >>" & vbLf & "endobj" & vbLf)

                        ' Obj 2: Pages
                        offsets.Add(pdf.Position)
                        writeAscii("2 0 obj" & vbLf & "<< /Type /Pages /Kids [3 0 R] /Count 1 >>" & vbLf & "endobj" & vbLf)

                        ' Obj 3: Page
                        offsets.Add(pdf.Position)
                        writeAscii(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                                                 "3 0 obj" & vbLf & "<< /Type /Page /Parent 2 0 R /Resources << /XObject << /Im0 4 0 R >> >> /MediaBox [0 0 {0:F2} {1:F2}] /Contents 5 0 R >>" & vbLf & "endobj" & vbLf,
                                                 pageW, pageH))

                        ' Obj 4: Image XObject (raw JPEG DCTDecode)
                        offsets.Add(pdf.Position)
                        writeAscii(String.Format("4 0 obj" & vbLf & "<< /Type /XObject /Subtype /Image /Width {0} /Height {1} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {2} >>" & vbLf & "stream" & vbLf,
                                                 img.Width, img.Height, jpegBytes.Length))
                        pdf.Write(jpegBytes, 0, jpegBytes.Length)
                        writeAscii(vbLf & "endstream" & vbLf & "endobj" & vbLf)

                        ' Obj 5: Content stream drawing image full-page
                        Dim contentStream As String = String.Format(System.Globalization.CultureInfo.InvariantCulture,
                                                                    "q {0:F2} 0 0 {1:F2} 0 0 cm /Im0 Do Q" & vbLf, pageW, pageH)
                        Dim contentBytes() As Byte = Encoding.ASCII.GetBytes(contentStream)

                        offsets.Add(pdf.Position)
                        writeAscii(String.Format("5 0 obj" & vbLf & "<< /Length {0} >>" & vbLf & "stream" & vbLf, contentBytes.Length))
                        pdf.Write(contentBytes, 0, contentBytes.Length)
                        writeAscii("endstream" & vbLf & "endobj" & vbLf)

                        Dim xrefPos As Long = pdf.Position

                        writeAscii(String.Format("xref" & vbLf & "0 {0}" & vbLf & "0000000000 65535 f " & vbLf, offsets.Count + 1))

                        For Each off As Long In offsets
                            writeAscii(String.Format("{0:0000000000} 00000 n " & vbLf, off))
                        Next

                        writeAscii(String.Format("trailer" & vbLf & "<< /Size {0} /Root 1 0 R >>" & vbLf & "startxref" & vbLf & "{1}" & vbLf & "%%EOF" & vbLf,
                                                 offsets.Count + 1, xrefPos))
                        Return pdf.ToArray()

                    End Using
                End Using

            Catch ex As Exception
                Logger.Warn("Could not wrap image as PDF for Ghostscript normalization: " & ex.Message)
                Return Nothing
            End Try

        End Function

        Private Shared Function DispatchImageViaGdi(settings As ServerSettings, targetPrinterName As String, jobName As String, data As Byte()) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = "GDI-Image"

            Try
                Using ms As New MemoryStream(data)
                    Using img As Image = Image.FromStream(ms)
                        Using pd As New PrintDocument()

                            pd.DocumentName = If(String.IsNullOrWhiteSpace(jobName), "IPP Image Job", jobName)
                            pd.PrinterSettings.PrinterName = targetPrinterName

                            If Not pd.PrinterSettings.IsValid Then
                                res.ErrorMessage = "Invalid Windows printer: '" & targetPrinterName & "'"
                                Return res
                            End If

                            If IsMicrosoftPrintToPdf(targetPrinterName) AndAlso settings.AutoSaveForMicrosoftPdf Then

                                Dim outPdf As String = BuildPdfOutputFile(settings, jobName)

                                pd.PrinterSettings.PrintToFile = True
                                pd.PrinterSettings.PrintFileName = outPdf
                                res.OutputPath = outPdf

                            End If

                            pd.PrintController = New StandardPrintController()
                            pd.DefaultPageSettings.Landscape = (img.Width > img.Height)

                            AddHandler pd.PrintPage, Sub(sender As Object, e As PrintPageEventArgs)
                                                         Dim bounds As Rectangle = e.MarginBounds
                                                         Dim ratioX As Double = bounds.Width / CDbl(img.Width)
                                                         Dim ratioY As Double = bounds.Height / CDbl(img.Height)
                                                         Dim ratio As Double = Math.Min(ratioX, ratioY)
                                                         Dim drawW As Integer = CInt(img.Width * ratio)
                                                         Dim drawH As Integer = CInt(img.Height * ratio)
                                                         Dim drawX As Integer = bounds.Left + (bounds.Width - drawW) \ 2
                                                         Dim drawY As Integer = bounds.Top + (bounds.Height - drawH) \ 2
                                                         e.Graphics.DrawImage(img, drawX, drawY, drawW, drawH)
                                                         e.HasMorePages = False
                                                     End Sub

                            pd.Print()
                        End Using
                    End Using
                End Using

                res.Success = True

                Return res

            Catch ex As Exception
                res.Success = False
                res.ErrorMessage = "GDI image print failed: " & ex.Message
                Return res
            End Try
        End Function

        Private Shared Function DispatchTextViaGdi(settings As ServerSettings, targetPrinterName As String, jobName As String, data As Byte()) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = "GDI-Text"

            Try
                Dim text As String = Encoding.UTF8.GetString(data)
                Dim remaining As String = text

                Using pd As New PrintDocument()

                    pd.DocumentName = If(String.IsNullOrWhiteSpace(jobName), "IPP Text Job", jobName)
                    pd.PrinterSettings.PrinterName = targetPrinterName

                    If Not pd.PrinterSettings.IsValid Then
                        res.ErrorMessage = "Invalid Windows printer: '" & targetPrinterName & "'"
                        Return res
                    End If

                    If IsMicrosoftPrintToPdf(targetPrinterName) AndAlso settings.AutoSaveForMicrosoftPdf Then

                        Dim outPdf As String = BuildPdfOutputFile(settings, jobName)

                        pd.PrinterSettings.PrintToFile = True
                        pd.PrinterSettings.PrintFileName = outPdf
                        res.OutputPath = outPdf

                    End If

                    pd.PrintController = New StandardPrintController()

                    Using font As New Font("Consolas", 10.0F, FontStyle.Regular)

                        AddHandler pd.PrintPage, Sub(sender As Object, e As PrintPageEventArgs)
                                                     Dim charsFitted As Integer = 0
                                                     Dim linesFilled As Integer = 0
                                                     Dim layoutSize As New SizeF(e.MarginBounds.Width, e.MarginBounds.Height)
                                                     e.Graphics.MeasureString(remaining, font, layoutSize, StringFormat.GenericTypographic, charsFitted, linesFilled)
                                                     e.Graphics.DrawString(remaining, font, Brushes.Black, e.MarginBounds, StringFormat.GenericTypographic)
                                                     remaining = remaining.Substring(charsFitted)
                                                     e.HasMorePages = (remaining.Length > 0)
                                                 End Sub

                        pd.Print()

                    End Using

                End Using

                res.Success = True

                Return res

            Catch ex As Exception
                res.Success = False
                res.ErrorMessage = "GDI text print failed: " & ex.Message
                Return res
            End Try

        End Function

        Private Shared Function DispatchRasterViaGdi(settings As ServerSettings, targetPrinterName As String, jobName As String, data As Byte(), isUrf As Boolean) As DispatchResult

            Dim res As New DispatchResult()

            res.ModeUsed = If(isUrf, "AppleURF-GDI", "PWGRaster-GDI")

            Dim pages As List(Of Bitmap) = Nothing

            Try

                pages = PwgUrfDecoder.DecodePages(data, isUrf)

                If pages Is Nothing OrElse pages.Count = 0 Then
                    res.Success = False
                    res.ErrorMessage = String.Format("Failed to decode any pages from {0} raster stream.", If(isUrf, "image/urf", "image/pwg-raster"))
                    Return res
                End If

                Dim pageIndex As Integer = 0
                Dim isPdfTestPrinter As Boolean = IsMicrosoftPrintToPdf(targetPrinterName) AndAlso settings.AutoSaveForMicrosoftPdf

                Using printDoc As New PrintDocument()

                    printDoc.DocumentName = If(String.IsNullOrWhiteSpace(jobName), "IPP Raster Job", jobName)
                    printDoc.PrinterSettings.PrinterName = targetPrinterName
                    printDoc.PrintController = New StandardPrintController()

                    If isPdfTestPrinter Then

                        Dim outPdf As String = BuildPdfOutputFile(settings, jobName)

                        printDoc.PrinterSettings.PrintToFile = True
                        printDoc.PrinterSettings.PrintFileName = outPdf
                        res.OutputPath = outPdf

                    End If

                    AddHandler printDoc.PrintPage, Sub(sender As Object, e As PrintPageEventArgs)
                                                       Dim bmp As Bitmap = pages(pageIndex)
                                                       Dim bounds As Rectangle = e.MarginBounds
                                                       Dim ratioX As Double = bounds.Width / CDbl(Math.Max(1, bmp.Width))
                                                       Dim ratioY As Double = bounds.Height / CDbl(Math.Max(1, bmp.Height))
                                                       Dim ratio As Double = Math.Min(ratioX, ratioY)
                                                       Dim drawW As Integer = CInt(Math.Round(bmp.Width * ratio))
                                                       Dim drawH As Integer = CInt(Math.Round(bmp.Height * ratio))
                                                       Dim drawX As Integer = bounds.Left + (bounds.Width - drawW) \ 2
                                                       Dim drawY As Integer = bounds.Top + (bounds.Height - drawH) \ 2
                                                       e.Graphics.DrawImage(bmp, New Rectangle(drawX, drawY, drawW, drawH))
                                                       pageIndex += 1
                                                       e.HasMorePages = (pageIndex < pages.Count)
                                                   End Sub

                    printDoc.Print()

                End Using

                res.Success = True
                res.UsedWindowsSpooler = True

                Logger.Info(String.Format("Printed {0} raster page(s) via {1} to '{2}'", pages.Count, res.ModeUsed, targetPrinterName))

            Catch ex As Exception
                res.Success = False
                res.ErrorMessage = res.ModeUsed & " print failed: " & ex.Message
            Finally

                If pages IsNot Nothing Then
                    For Each bmp As Bitmap In pages
                        Try
                            bmp.Dispose()
                        Catch
                        End Try
                    Next
                End If

            End Try

            Return res

        End Function

    End Class

End Namespace