Imports System.IO
Imports System.Net
Imports System.Net.Sockets
Imports System.Threading

Namespace IppServer

    Public Class IppHttpServer

        Private _settings As ServerSettings
        Private _printers As List(Of SharedPrinterEntry)
        Private _defaultAliasPrinter As SharedPrinterEntry
        Private ReadOnly _jobManager As JobManager
        Private _listener As TcpListener
        Private _running As Boolean = False
        Private _acceptThread As Thread
        Private _advertisedIp As String

        Public Sub New(settings As ServerSettings, targetPrinterName As String, jobManager As JobManager, advertisedIp As String)
            Me.New(settings, NormalizePrintersList(settings, targetPrinterName, Nothing), jobManager, advertisedIp)
        End Sub

        Public Sub New(settings As ServerSettings, printers As List(Of SharedPrinterEntry), jobManager As JobManager, advertisedIp As String)

            _settings = settings
            _printers = NormalizePrintersList(settings, String.Empty, printers)
            _jobManager = jobManager
            _advertisedIp = advertisedIp

        End Sub

        Public Sub UpdateConfig(settings As ServerSettings, targetPrinterName As String)

            _settings = settings
            _printers = NormalizePrintersList(settings, targetPrinterName, Nothing)

        End Sub

        Public Sub UpdateConfig(settings As ServerSettings, printers As List(Of SharedPrinterEntry))

            _settings = settings
            _printers = NormalizePrintersList(settings, String.Empty, printers)

        End Sub

        Public Sub UpdateDefaultAliasPrinter(aliasPrinter As SharedPrinterEntry)

            _defaultAliasPrinter = aliasPrinter

        End Sub

        Public Sub UpdateAdvertisedIp(advertisedIp As String)

            If Not String.IsNullOrWhiteSpace(advertisedIp) Then
                _advertisedIp = advertisedIp.Trim()
            End If

        End Sub

        Private Shared Function NormalizePrintersList(settings As ServerSettings, fallbackTarget As String, printers As List(Of SharedPrinterEntry)) As List(Of SharedPrinterEntry)

            Dim list As New List(Of SharedPrinterEntry)()

            If printers IsNot Nothing AndAlso printers.Count > 0 Then
                list.AddRange(printers)
            Else
                Dim entry As New SharedPrinterEntry()
                entry.TargetPrinterName = fallbackTarget
                entry.ResourcePath = settings.ResourcePath
                entry.WsdDevicePath = "/wsd/device"
                entry.WsdPrintPath = "/wsd/print"
                entry.DisplayName = settings.DisplayName
                entry.ServiceName = settings.ServiceName
                entry.Uuid = settings.Uuid
                entry.ColorSupported = settings.ColorSupported
                list.Add(entry)
            End If

            Return list

        End Function

        Private Function ResolvePrinterForPath(pathOnly As String) As SharedPrinterEntry

            Dim list As List(Of SharedPrinterEntry) = _printers
            Dim aliasP As SharedPrinterEntry = _defaultAliasPrinter
            Dim normalized As String = If(pathOnly, String.Empty).Trim().TrimEnd("/"c)

            If list Is Nothing OrElse list.Count = 0 Then
                Return If(aliasP, NormalizePrintersList(_settings, String.Empty, Nothing)(0))
            End If

            If normalized.Length > 0 Then

                For Each p As SharedPrinterEntry In list

                    Dim ippP As String = If(p.ResourcePath, String.Empty).TrimEnd("/"c)
                    Dim wsdDev As String = If(p.WsdDevicePath, String.Empty).TrimEnd("/"c)
                    Dim wsdPrt As String = If(p.WsdPrintPath, String.Empty).TrimEnd("/"c)

                    If String.Equals(normalized, ippP, StringComparison.OrdinalIgnoreCase) OrElse
                       String.Equals(normalized, wsdDev, StringComparison.OrdinalIgnoreCase) OrElse
                       String.Equals(normalized, wsdPrt, StringComparison.OrdinalIgnoreCase) Then
                        Return p
                    End If
                Next

            End If

            ' In multi-printer mode, route base paths (/ipp/print, /wsd/device, /wsd/print) to the Windows default printer alias (unadvertised).
            If list.Count > 1 AndAlso aliasP IsNot Nothing Then

                Dim baseIpp As String = If(aliasP.ResourcePath, _settings.ResourcePath).TrimEnd("/"c)

                If normalized.Length = 0 OrElse
                   String.Equals(normalized, baseIpp, StringComparison.OrdinalIgnoreCase) OrElse
                   String.Equals(normalized, "/wsd/device", StringComparison.OrdinalIgnoreCase) OrElse
                   String.Equals(normalized, "/wsd/print", StringComparison.OrdinalIgnoreCase) Then
                    Return aliasP
                End If

            End If

            Return list(0)

        End Function

        Public Sub Start()

            If _running Then Return

            Dim bindIp As IPAddress = IPAddress.Any

            If Not String.IsNullOrWhiteSpace(_settings.BindAddress) AndAlso _settings.BindAddress <> "0.0.0.0" Then
                IPAddress.TryParse(_settings.BindAddress, bindIp)
            End If

            _listener = New TcpListener(bindIp, _settings.Port)
            _listener.Start()
            _running = True

            _acceptThread = New Thread(AddressOf AcceptLoop)
            _acceptThread.IsBackground = True
            _acceptThread.Name = "IppHttpAcceptLoop"
            _acceptThread.Start()

            Logger.Info(String.Format("IPP HTTP server listening on http://{0}:{1}{2} (status page: http://{3}:{1}/)",
                                      bindIp.ToString(), _settings.Port, _settings.ResourcePath, _advertisedIp))
        End Sub

        Public Sub [Stop]()

            _running = False

            Try
                If _listener IsNot Nothing Then
                    _listener.Stop()
                End If
            Catch
            End Try

        End Sub

        Private Sub AcceptLoop()

            While _running

                Try

                    Dim client As TcpClient = _listener.AcceptTcpClient()

                    ThreadPool.QueueUserWorkItem(AddressOf HandleClient, client)

                Catch ex As SocketException
                    If _running Then
                        Logger.Warn("SocketException in AcceptLoop: " & ex.Message)
                    End If
                Catch ex As ObjectDisposedException
                    Exit While
                Catch ex As Exception
                    If _running Then
                        Logger.Error("Unexpected error in AcceptLoop", ex)
                    End If
                End Try

            End While

        End Sub

        Private Sub HandleClient(state As Object)

            Dim client As TcpClient = CType(state, TcpClient)
            Try
                client.ReceiveTimeout = 15000
                client.SendTimeout = 30000

                Using ns As NetworkStream = client.GetStream()

                    While _running

                        Dim headerText As String = String.Empty

                        Try
                            headerText = ReadHttpHeaders(ns)
                        Catch ioEx As IOException
                            ' Idle keep-alive or port-probe timeout; close quietly
                            Logger.Debug("Idle/probe socket closed: " & client.Client.RemoteEndPoint.ToString())
                            Exit While
                        End Try

                        If String.IsNullOrEmpty(headerText) Then
                            Exit While
                        End If

                        Logger.Debug("==== INCOMING CONNECTION DETECTED ====")

                        Dim lines() As String = headerText.Split(New String() {vbCrLf}, StringSplitOptions.None)

                        If lines.Length = 0 Then Exit While

                        Dim reqParts() As String = lines(0).Split(" "c)

                        If reqParts.Length < 2 Then
                            WriteHttpResponse(ns, "400 Bad Request", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Malformed HTTP request"), True)
                            Exit While
                        End If

                        Dim method As String = reqParts(0).Trim().ToUpperInvariant()
                        Dim rawPath As String = reqParts(1).Trim()
                        Dim httpVersion As String = If(reqParts.Length >= 3, reqParts(2).Trim().ToUpperInvariant(), "HTTP/1.1")
                        Dim pathOnly As String = rawPath
                        Dim qIdx As Integer = rawPath.IndexOf("?"c)

                        If qIdx >= 0 Then
                            pathOnly = rawPath.Substring(0, qIdx)
                        End If

                        Dim headers As New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)

                        For i As Integer = 1 To lines.Length - 1

                            Dim colon As Integer = lines(i).IndexOf(":"c)

                            If colon > 0 Then
                                Dim k As String = lines(i).Substring(0, colon).Trim()
                                Dim v As String = lines(i).Substring(colon + 1).Trim()
                                headers(k) = v
                            End If

                        Next

                        Dim connHeader As String = String.Empty

                        If Not headers.TryGetValue("Connection", connHeader) OrElse connHeader Is Nothing Then
                            connHeader = String.Empty
                        End If

                        Dim closeAfter As Boolean = (httpVersion = "HTTP/1.0") OrElse connHeader.ToLowerInvariant().Contains("close")

                        Dim expectHeader As String = String.Empty

                        If headers.TryGetValue("Expect", expectHeader) AndAlso expectHeader IsNot Nothing AndAlso expectHeader.ToLowerInvariant().Contains("100-continue") Then

                            Dim contBytes() As Byte = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue" & vbCrLf & vbCrLf)

                            ns.Write(contBytes, 0, contBytes.Length)
                            ns.Flush()

                        End If

                        Dim hostHeader As String = _advertisedIp & ":" & _settings.Port.ToString()
                        Dim reqHost As String = Nothing

                        If headers.TryGetValue("Host", reqHost) AndAlso Not String.IsNullOrWhiteSpace(reqHost) Then
                            hostHeader = reqHost
                        End If

                        Logger.Debug(String.Format("HTTP {0} {1} from {2} (keepAlive={3})", method, rawPath, client.Client.RemoteEndPoint, Not closeAfter))

                        If method = "GET" AndAlso (pathOnly = "/" OrElse pathOnly.Equals("/status", StringComparison.OrdinalIgnoreCase)) Then

                            Dim html() As Byte = Encoding.UTF8.GetBytes(BuildStatusHtml())

                            WriteHttpResponse(ns, "200 OK", "text/html; charset=utf-8", html, closeAfter)

                        ElseIf method = "POST" AndAlso (pathOnly.Equals("/wsd/device", StringComparison.OrdinalIgnoreCase) OrElse pathOnly.StartsWith("/wsd/device/", StringComparison.OrdinalIgnoreCase)) Then

                            Dim body() As Byte = ReadHttpBody(ns, headers)
                            Dim matchedPrinter As SharedPrinterEntry = ResolvePrinterForPath(pathOnly)
                            Dim metaXml As String = WsdResponder.BuildDeviceMetadataXml(_settings, matchedPrinter, _advertisedIp, body)
                            Dim respBytes() As Byte = Encoding.UTF8.GetBytes(metaXml)

                            Logger.Debug(String.Format("  <- WSD WS-Transfer GetResponse for '{0}' ({1} bytes)", matchedPrinter.TargetPrinterName, respBytes.Length))
                            WriteHttpResponse(ns, "200 OK", "application/soap+xml; charset=utf-8", respBytes, closeAfter)

                        ElseIf method = "POST" AndAlso (pathOnly.Equals("/wsd/print", StringComparison.OrdinalIgnoreCase) OrElse pathOnly.StartsWith("/wsd/print/", StringComparison.OrdinalIgnoreCase)) Then

                            Dim body() As Byte = ReadHttpBody(ns, headers)
                            Dim bodyLen As Integer = If(body IsNot Nothing, body.Length, 0)
                            Dim matchedPrinter As SharedPrinterEntry = ResolvePrinterForPath(pathOnly)
                            Dim wsResp As WsPrintResponse = WsPrintHandler.HandleRequest(headers, body, _settings, matchedPrinter, _jobManager, _advertisedIp)

                            Logger.Debug(String.Format("  <- WS-Print {0} for '{1}' ({2} bytes)", wsResp.StatusLine, matchedPrinter.TargetPrinterName, wsResp.BodyBytes.Length))
                            WriteHttpResponse(ns, wsResp.StatusLine, wsResp.ContentType, wsResp.BodyBytes, closeAfter)

                            If bodyLen >= 262144 Then
                                body = Nothing
                                Program.RequestMemoryTrim(5)
                            End If

                        ElseIf method = "POST" Then

                            Dim body() As Byte = ReadHttpBody(ns, headers)
                            Dim bodyLen As Integer = If(body IsNot Nothing, body.Length, 0)
                            Dim matchedPrinter As SharedPrinterEntry = ResolvePrinterForPath(pathOnly)
                            Dim respBytes() As Byte = ProcessIppRequest(body, hostHeader, matchedPrinter)

                            Logger.Debug(String.Format("  <- Sending HTTP 200 OK (application/ipp, {0} bytes, keepAlive={1})", respBytes.Length, Not closeAfter))
                            WriteHttpResponse(ns, "200 OK", "application/ipp", respBytes, closeAfter)

                            If bodyLen >= 262144 Then
                                body = Nothing
                                Program.RequestMemoryTrim(5)
                            End If

                        Else
                            WriteHttpResponse(ns, "404 Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), closeAfter)
                        End If

                        If closeAfter Then
                            Exit While
                        End If

                    End While
                End Using
            Catch ex As IOException
                Logger.Debug("Client IO closed: " & ex.Message)
            Catch ex As Exception
                Logger.Error("Error handling HTTP client", ex)
            Finally

                Try
                    client.Close()
                Catch
                End Try

            End Try

        End Sub

        Private Function ReadHttpHeaders(ns As NetworkStream) As String

            Dim ms As New MemoryStream()
            Dim b(0) As Byte
            Dim state As Integer = 0

            ' Look for \r\n\r\n (limit header size to 64 KB)
            While ms.Length < 65536

                Dim read As Integer = ns.Read(b, 0, 1)

                If read <= 0 Then
                    Exit While
                End If

                Dim ch As Byte = b(0)

                ms.WriteByte(ch)

                If state = 0 AndAlso ch = 13 Then
                    state = 1
                ElseIf state = 1 AndAlso ch = 10 Then
                    state = 2
                ElseIf state = 2 AndAlso ch = 13 Then
                    state = 3
                ElseIf state = 3 AndAlso ch = 10 Then
                    Exit While
                Else
                    state = If(ch = 13, 1, 0)
                End If

            End While

            If ms.Length = 0 Then
                Return String.Empty
            End If

            Return Encoding.ASCII.GetString(ms.ToArray())

        End Function

        Private Function ReadHttpBody(ns As NetworkStream, headers As Dictionary(Of String, String)) As Byte()

            Dim te As String = String.Empty

            If headers.TryGetValue("Transfer-Encoding", te) AndAlso te.ToLowerInvariant().Contains("chunked") Then
                Return ReadChunkedBody(ns)
            End If

            Dim clStr As String = String.Empty
            Dim contentLength As Integer = 0

            If headers.TryGetValue("Content-Length", clStr) Then
                Integer.TryParse(clStr, contentLength)
            End If

            If contentLength <= 0 Then
                Return New Byte() {}
            End If

            Dim buffer(contentLength - 1) As Byte
            Dim offset As Integer = 0

            While offset < contentLength

                Dim read As Integer = ns.Read(buffer, offset, contentLength - offset)

                If read <= 0 Then
                    Exit While
                End If

                offset += read

            End While

            If offset < contentLength Then

                Dim trimmed(offset - 1) As Byte

                System.Buffer.BlockCopy(buffer, 0, trimmed, 0, offset)
                Return trimmed

            End If

            Return buffer

        End Function

        Private Function ReadChunkedBody(ns As NetworkStream) As Byte()

            Dim result As New MemoryStream()
            Dim emptyLineStreak As Integer = 0

            While True

                Dim sizeLineRaw As String = ReadLineAsciiOrNull(ns)

                If sizeLineRaw Is Nothing Then
                    Exit While
                End If

                Dim sizeLine As String = sizeLineRaw.Trim()

                If sizeLine.Length = 0 Then

                    emptyLineStreak += 1

                    If emptyLineStreak > 4 Then Exit While
                    Continue While

                End If

                emptyLineStreak = 0

                Dim semi As Integer = sizeLine.IndexOf(";"c)

                If semi >= 0 Then
                    sizeLine = sizeLine.Substring(0, semi).Trim()
                End If

                Dim chunkSize As Integer = Convert.ToInt32(sizeLine, 16)

                If chunkSize = 0 Then

                    While True

                        Dim trailer As String = ReadLineAsciiOrNull(ns)

                        If trailer Is Nothing OrElse trailer.Length = 0 Then Exit While

                    End While

                    Exit While

                End If

                Dim buf(chunkSize - 1) As Byte
                Dim offset As Integer = 0

                While offset < chunkSize

                    Dim read As Integer = ns.Read(buf, offset, chunkSize - offset)

                    If read <= 0 Then
                        Throw New EndOfStreamException("Unexpected EOF in chunked HTTP body.")
                    End If

                    offset += read

                End While

                result.Write(buf, 0, chunkSize)

                ' Consume chunk trailing CRLF
                ReadLineAsciiOrNull(ns)

            End While

            Return result.ToArray()

        End Function

        Private Function ReadLineAsciiOrNull(ns As NetworkStream) As String

            Dim ms As New MemoryStream()
            Dim b(0) As Byte
            Dim sawAnyByte As Boolean = False

            While True

                Dim read As Integer = ns.Read(b, 0, 1)

                If read <= 0 Then
                    If Not sawAnyByte Then Return Nothing
                    Exit While
                End If

                sawAnyByte = True

                If b(0) = 10 Then Exit While ' 

                If b(0) <> 13 Then ms.WriteByte(b(0)) ' skip 

            End While

            Return Encoding.ASCII.GetString(ms.ToArray())

        End Function

        Private Function ReadLineAscii(ns As NetworkStream) As String

            Dim ms As New MemoryStream()
            Dim b(0) As Byte

            While True

                Dim read As Integer = ns.Read(b, 0, 1)

                If read <= 0 Then Exit While
                If b(0) = 10 Then Exit While ' \n
                If b(0) <> 13 Then ms.WriteByte(b(0)) ' skip \r

            End While

            Return Encoding.ASCII.GetString(ms.ToArray())

        End Function

        Private Sub WriteHttpResponse(ns As NetworkStream, statusLine As String, contentType As String, body As Byte(), closeAfter As Boolean)
            Dim sb As New StringBuilder()

            sb.AppendFormat("HTTP/1.1 {0}", statusLine).Append(vbCrLf)
            sb.AppendFormat("Content-Type: {0}", contentType).Append(vbCrLf)
            sb.AppendFormat("Content-Length: {0}", body.Length).Append(vbCrLf)
            sb.Append(If(closeAfter, "Connection: close", "Connection: keep-alive")).Append(vbCrLf)
            sb.Append("Server: IPP-Bridge-Printer/1.0").Append(vbCrLf)
            sb.Append(vbCrLf)

            Dim headerBytes() As Byte = Encoding.ASCII.GetBytes(sb.ToString())

            ns.Write(headerBytes, 0, headerBytes.Length)

            If body.Length > 0 Then
                ns.Write(body, 0, body.Length)
            End If

            ns.Flush()

        End Sub

        Private Function BuildPrinterUri(hostHeader As String, printer As SharedPrinterEntry) As String

            Dim hostPart As String = If(String.IsNullOrWhiteSpace(hostHeader), _advertisedIp & ":" & _settings.Port.ToString(), hostHeader)

            Dim rp As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.ResourcePath), printer.ResourcePath, _settings.ResourcePath)

            Return String.Format("ipp://{0}{1}", hostPart, rp)

        End Function

        Private Function ProcessIppRequest(body As Byte(), hostHeader As String, printer As SharedPrinterEntry) As Byte()

            Dim req As IppRequest

            Try
                req = IppParser.Parse(body)
            Catch ex As Exception

                Logger.Warn("Failed to parse IPP request: " & ex.Message)

                Dim bad As New IppResponseWriter(1, 1, IppStatusCodes.ClientErrorBadRequest, 1)

                bad.WriteString(IppTags.TextWithoutLanguage, "status-message", "Invalid IPP request: " & ex.Message)

                Return bad.ToByteArray()

            End Try

            Dim opName As String = IppOperations.GetName(req.OperationId)

            Logger.Info(String.Format("IPP Request: {0} (v{1}.{2}, reqId={3}, docBytes={4})",
                                      opName, req.VersionMajor, req.VersionMinor, req.RequestId, req.DocumentData.Length))

            Dim printerUri As String = BuildPrinterUri(hostHeader, printer)

            Select Case req.OperationId
                Case IppOperations.GetPrinterAttributes
                    Logger.Debug("Client wants printer attributes")
                    Return HandleGetPrinterAttributes(req, printerUri, printer)

                Case IppOperations.ValidateJob
                    Logger.Debug("Client wants to validate print job")
                    Return HandleValidateJob(req)

                Case IppOperations.PrintJob
                    Logger.Debug("Client wants print job")
                    Return HandlePrintJob(req, printerUri, printer)

                Case IppOperations.CreateJob
                    Logger.Debug("Client wants to create print job")
                    Return HandleCreateJob(req, printerUri, printer)

                Case IppOperations.SendDocument
                    Logger.Debug("Client wants to send documents")
                    Return HandleSendDocument(req, printerUri)

                Case IppOperations.GetJobAttributes
                    Logger.Debug("Client wants print job attributes")
                    Return HandleGetJobAttributes(req, printerUri)

                Case IppOperations.GetJobs
                    Logger.Debug("Client wants print jobs")
                    Return HandleGetJobs(req, printerUri)

                Case IppOperations.CancelJob
                    Logger.Debug("Client wants to cancel print job")
                    Return HandleCancelJob(req)

                Case IppOperations.IdentifyPrinter
                    Logger.Info("Identify-Printer requested by client!")
                    Console.Beep()
                    Dim idResp As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)
                    Return idResp.ToByteArray()

                Case Else
                    Logger.Warn("Unsupported IPP operation: " & opName)

                    Dim unsup As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.ServerErrorOperationNotSupported, req.RequestId)

                    unsup.WriteString(IppTags.TextWithoutLanguage, "status-message", "Operation not supported: " & opName)

                    Return unsup.ToByteArray()
            End Select

        End Function

        Private Function HandleGetPrinterAttributes(req As IppRequest, printerUri As String, printer As SharedPrinterEntry) As Byte()

            Dim status As PrinterStatusInfo = WinSpooler.GetPrinterStatus(printer.TargetPrinterName)
            Dim reqAttrs As HashSet(Of String) = req.GetRequestedAttributes()
            Dim reqPrinterUri As String = req.GetStringAttribute(IppTags.OperationAttributes, "printer-uri", String.Empty)

            Logger.Debug(String.Format("  -> uri='{4}', printer-state={0} ({1}), accepting={2}, reqAttrs=[{3}]",
                                       status.IppState, String.Join(",", status.IppStateReasons.ToArray()),
                                       status.IsAcceptingJobs, String.Join(",", reqAttrs.ToArray()), reqPrinterUri))

            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            w.BeginGroup(IppTags.PrinterAttributes)

            w.WriteString(IppTags.Uri, "printer-uri-supported", printerUri)
            w.WriteString(IppTags.Keyword, "uri-security-supported", "none")
            w.WriteString(IppTags.Keyword, "uri-authentication-supported", "none")

            w.WriteString(IppTags.NameWithoutLanguage, "printer-name", printer.DisplayName)
            w.WriteString(IppTags.NameWithoutLanguage, "printer-dns-sd-name", printer.ServiceName)
            w.WriteString(IppTags.TextWithoutLanguage, "printer-info", _settings.Info)
            w.WriteString(IppTags.TextWithoutLanguage, "printer-location", _settings.Location)
            w.WriteString(IppTags.TextWithoutLanguage, "printer-make-and-model", _settings.MakeAndModel)
            w.WriteString(IppTags.Uri, "printer-uuid", "urn:uuid:" & printer.Uuid)
            w.WriteString(IppTags.TextWithoutLanguage, "printer-state-message", status.StatusMessage)

            w.WriteInt(IppTags.Enum, "printer-state", status.IppState)
            w.WriteStrings(IppTags.Keyword, "printer-state-reasons", status.IppStateReasons)
            w.WriteBool("printer-is-accepting-jobs", status.IsAcceptingJobs)
            w.WriteInt(IppTags.Integer, "queued-job-count", status.QueuedJobs)
            w.WriteInt(IppTags.Integer, "printer-up-time", _jobManager.GetUpTimeSeconds())
            w.WriteDateTime("printer-current-time", DateTime.UtcNow)

            w.WriteStrings(IppTags.Keyword, "ipp-versions-supported", New String() {"1.1", "2.0"})
            w.WriteInt(IppTags.Enum, "operations-supported", CInt(IppOperations.PrintJob))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.ValidateJob))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.CreateJob))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.SendDocument))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.CancelJob))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.GetJobAttributes))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.GetJobs))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.GetPrinterAttributes))
            w.WriteInt(IppTags.Enum, String.Empty, CInt(IppOperations.IdentifyPrinter))

            w.WriteString(IppTags.Charset, "charset-configured", "utf-8")
            w.WriteString(IppTags.Charset, "charset-supported", "utf-8")
            w.WriteString(IppTags.NaturalLanguage, "natural-language-configured", "en")
            w.WriteString(IppTags.NaturalLanguage, "generated-natural-language-supported", "en")

            Dim defaultFormat As String = If(_settings.DocumentFormatsSupported.Length > 0, _settings.DocumentFormatsSupported(0), "application/pdf")

            w.WriteString(IppTags.MimeMediaType, "document-format-default", defaultFormat)
            w.WriteString(IppTags.MimeMediaType, "document-format-preferred", defaultFormat)
            w.WriteStrings(IppTags.MimeMediaType, "document-format-supported", _settings.DocumentFormatsSupported)

            w.WriteString(IppTags.Keyword, "pdl-override-supported", "attempted")
            w.WriteString(IppTags.Keyword, "compression-supported", "none")
            w.WriteBool("color-supported", printer.ColorSupported)
            w.WriteBool("multiple-document-jobs-supported", False)
            w.WriteString(IppTags.Keyword, "print-color-mode-default", If(printer.ColorSupported, "color", "monochrome"))

            If printer.ColorSupported Then
                w.WriteStrings(IppTags.Keyword, "print-color-mode-supported", New String() {"color", "monochrome"})
            Else
                w.WriteString(IppTags.Keyword, "print-color-mode-supported", "monochrome")
            End If

            w.WriteString(IppTags.Keyword, "sides-default", "one-sided")

            If _settings.DuplexSupported Then
                w.WriteStrings(IppTags.Keyword, "sides-supported", New String() {"one-sided", "two-sided-long-edge", "two-sided-short-edge"})
            Else
                w.WriteString(IppTags.Keyword, "sides-supported", "one-sided")
            End If

            w.WriteInt(IppTags.Integer, "copies-default", 1)
            w.WriteRangeOfInt("copies-supported", 1, If(_settings.CopiesSupported, 99, 1))

            w.WriteInt(IppTags.Enum, "print-quality-default", 4)
            w.WriteInt(IppTags.Enum, "print-quality-supported", 3)
            w.WriteInt(IppTags.Enum, String.Empty, 4)
            w.WriteInt(IppTags.Enum, String.Empty, 5)

            w.WriteInt(IppTags.Enum, "orientation-requested-default", 3)
            w.WriteInt(IppTags.Enum, "orientation-requested-supported", 3)
            w.WriteInt(IppTags.Enum, String.Empty, 4)

            w.WriteResolution("printer-resolution-default", 300, 300)
            w.WriteResolution("printer-resolution-supported", 300, 300)
            w.WriteResolution(String.Empty, 600, 600)

            w.WriteString(IppTags.Keyword, "media-default", _settings.MediaDefault)
            w.WriteString(IppTags.Keyword, "media-ready", _settings.MediaDefault)
            w.WriteStrings(IppTags.Keyword, "media-supported", _settings.MediaSupported)
            w.WriteStrings(IppTags.Keyword, "media-source-supported", New String() {"auto", "main"})
            w.WriteString(IppTags.Keyword, "media-type-default", "stationery")
            w.WriteStrings(IppTags.Keyword, "media-type-supported", New String() {"stationery", "photographic", "envelope"})
            w.WriteStrings(IppTags.Keyword, "output-bin-supported", New String() {"face-up"})
            w.WriteString(IppTags.Keyword, "output-bin-default", "face-up")
            w.WriteString(IppTags.Keyword, "print-scaling-default", "auto")
            w.WriteStrings(IppTags.Keyword, "print-scaling-supported", New String() {"auto", "auto-fit", "fill", "fit", "none"})
            w.WriteInt(IppTags.Enum, "finishings-default", 3)
            w.WriteInt(IppTags.Enum, "finishings-supported", 3)
            w.WriteStrings(IppTags.Keyword, "pdf-versions-supported", New String() {"iso-32000-1_2008", "adobe-1.7", "adobe-1.6", "adobe-1.5", "adobe-1.4"})
            w.WriteStrings(IppTags.Keyword, "job-creation-attributes-supported", New String() {"copies", "sides", "media", "print-color-mode", "print-quality", "orientation-requested", "print-scaling"})
            w.WriteString(IppTags.Keyword, "which-jobs-supported", "completed")
            w.WriteString(IppTags.Keyword, String.Empty, "not-completed")
            w.WriteString(IppTags.Keyword, String.Empty, "all")
            w.WriteInt(IppTags.Integer, "media-left-margin-supported", 0)
            w.WriteInt(IppTags.Integer, "media-right-margin-supported", 0)
            w.WriteInt(IppTags.Integer, "media-top-margin-supported", 0)
            w.WriteInt(IppTags.Integer, "media-bottom-margin-supported", 0)
            w.WriteInt(IppTags.Integer, "number-up-default", 1)
            w.WriteInt(IppTags.Integer, "number-up-supported", 1)
            w.WriteInt(IppTags.Integer, "pages-per-minute", 10)
            w.WriteString(IppTags.Keyword, "media-source-default", "auto")
            w.WriteStrings(IppTags.Keyword, "media-col-supported", New String() {"media-type", "media-size", "media-source", "media-top-margin", "media-left-margin", "media-right-margin", "media-bottom-margin"})
            w.WriteString(IppTags.Keyword, "multiple-document-handling-default", "separate-documents-collated-copies")
            w.WriteStrings(IppTags.Keyword, "multiple-document-handling-supported", New String() {"single-document", "separate-documents-uncollated-copies", "separate-documents-collated-copies"})
            w.WriteRangeOfInt("job-impressions-supported", 1, 999)
            w.WriteRangeOfInt("job-media-sheets-supported", 1, 999)

            If printer.ColorSupported Then
                w.WriteInt(IppTags.Integer, "pages-per-minute-color", 10)
            End If


            ' Media size & collection attributes (RFC 8010/8011, PWG 5100.7) required by Windows 11 IPP Class Driver
            Dim defaultDims() As Integer = GetMediaDimensions(_settings.MediaDefault)

            w.WriteMediaCol("media-col-default", defaultDims(0), defaultDims(1), "auto", "stationery", 0)
            w.WriteMediaCol("media-col-ready", defaultDims(0), defaultDims(1), "auto", "stationery", 0)


            Dim firstSize As Boolean = True

            For Each mName As String In _settings.MediaSupported

                Dim dims() As Integer = GetMediaDimensions(mName)

                w.WriteMediaSizeCollection(If(firstSize, "media-size-supported", String.Empty), dims(0), dims(1))
                firstSize = False

            Next


            Dim firstDb As Boolean = True

            For Each mName As String In _settings.MediaSupported

                Dim dims() As Integer = GetMediaDimensions(mName)

                w.WriteMediaCol(If(firstDb, "media-col-database", String.Empty), dims(0), dims(1), "auto", "stationery", 0)

                firstDb = False

            Next

            ' IPP Everywhere / driverless capability & fallback attributes (Linux CUPS, macOS AirPrint, Mopria)
            Dim supportsPdf As Boolean = False
            Dim supportsPwg As Boolean = False
            Dim supportsUrf As Boolean = False
            Dim supportsJpeg As Boolean = False

            For Each df As String In _settings.DocumentFormatsSupported
                If String.Equals(df, "application/pdf", StringComparison.OrdinalIgnoreCase) Then supportsPdf = True
                If String.Equals(df, "image/pwg-raster", StringComparison.OrdinalIgnoreCase) Then supportsPwg = True
                If String.Equals(df, "image/urf", StringComparison.OrdinalIgnoreCase) Then supportsUrf = True
                If String.Equals(df, "image/jpeg", StringComparison.OrdinalIgnoreCase) Then supportsJpeg = True
            Next

            If supportsPdf Then
                w.WriteString(IppTags.Keyword, "ipp-features-supported", "ipp-everywhere")
                w.WriteRangeOfInt("pdf-k-octets-supported", 0, 102400)
            End If


            If supportsPwg Then

                w.WriteResolution("pwg-raster-document-resolution-supported", 300, 300)
                w.WriteResolution(String.Empty, 600, 600)
                w.WriteString(IppTags.Keyword, "pwg-raster-document-sheet-back", "normal")

                If printer.ColorSupported Then
                    w.WriteStrings(IppTags.Keyword, "pwg-raster-document-type-supported", New String() {"srgb_8", "sgray_8"})
                Else
                    w.WriteString(IppTags.Keyword, "pwg-raster-document-type-supported", "sgray_8")
                End If

            End If


            If supportsUrf Then

                Dim urfValues As New List(Of String)(New String() {"W8", "CP1", "RS300-600", "V1.4", "PQ3-4-5", "DM1"})

                If printer.ColorSupported Then urfValues.Add("SRGB24")

                w.WriteStrings(IppTags.Keyword, "urf-supported", urfValues)

            End If


            If supportsJpeg Then
                w.WriteRangeOfInt("jpeg-k-octets-supported", 0, 102400)
                w.WriteString(IppTags.Keyword, "jpeg-features-supported", "none")
            End If

            w.WriteString(IppTags.Keyword, "identify-actions-default", "sound")
            w.WriteString(IppTags.Keyword, "identify-actions-supported", "sound")
            w.WriteString(IppTags.Keyword, "print-content-optimize-default", "auto")
            w.WriteString(IppTags.Keyword, "print-content-optimize-supported", "auto")

            Return w.ToByteArray()

        End Function

        Private Shared Function GetMediaDimensions(mediaKeyword As String) As Integer()

            If String.IsNullOrEmpty(mediaKeyword) Then
                Return New Integer() {21000, 29700} ' ISO A4 fallback
            End If

            Select Case mediaKeyword.Trim().ToLowerInvariant()
                Case "iso_a4_210x297mm" : Return New Integer() {21000, 29700}
                Case "iso_a3_297x420mm" : Return New Integer() {29700, 42000}
                Case "iso_a5_148x210mm" : Return New Integer() {14800, 21000}
                Case "iso_b5_176x250mm" : Return New Integer() {17600, 25000}
                Case "iso_dl_110x220mm" : Return New Integer() {11000, 22000}
                Case "na_letter_8.5x11in" : Return New Integer() {21590, 27940}
                Case "na_legal_8.5x14in" : Return New Integer() {21590, 35560}
                Case "na_index-4x6_4x6in" : Return New Integer() {10160, 15240}
                Case "na_5x7_5x7in" : Return New Integer() {12700, 17780}
                Case "na_number-10_4.125x9.5in" : Return New Integer() {10477, 24130}
                Case Else : Return New Integer() {21000, 29700}
            End Select

        End Function

        Private Function HandleValidateJob(req As IppRequest) As Byte()

            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            Return w.ToByteArray()

        End Function

        Private Function HandlePrintJob(req As IppRequest, printerUri As String, printer As SharedPrinterEntry) As Byte()

            Dim jobName As String = req.GetStringAttribute(IppTags.OperationAttributes, "job-name", "IPP Print Job")
            Dim user As String = req.GetStringAttribute(IppTags.OperationAttributes, "requesting-user-name", "network-client")
            Dim docFormat As String = req.GetStringAttribute(IppTags.OperationAttributes, "document-format", "application/octet-stream")

            Dim rec As PrintJobRecord = _jobManager.CreateJob(printer.TargetPrinterName, jobName, user, docFormat)
            Dim errMsg As String = String.Empty

            _jobManager.SubmitDocument(rec.IppJobId, req.DocumentData, jobName, docFormat, errMsg)

            Dim statusCode As UShort = If(errMsg.Length = 0, IppStatusCodes.SuccessfulOk, IppStatusCodes.ServerErrorInternalError)
            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, statusCode, req.RequestId)

            If errMsg.Length > 0 Then
                w.WriteString(IppTags.TextWithoutLanguage, "status-message", errMsg)
            End If

            WriteJobAttributesGroup(w, rec, printerUri)
            Logger.Info(String.Format("  -> Print-Job response: status=0x{0:X4}, job-id={1}, job-state={2} ({3})",
                                      statusCode, rec.IppJobId, rec.IppState, rec.StateReason))

            Return w.ToByteArray()

        End Function

        Private Function HandleCreateJob(req As IppRequest, printerUri As String, printer As SharedPrinterEntry) As Byte()

            Dim jobName As String = req.GetStringAttribute(IppTags.OperationAttributes, "job-name", "IPP Print Job")
            Dim user As String = req.GetStringAttribute(IppTags.OperationAttributes, "requesting-user-name", "network-client")
            Dim docFormat As String = req.GetStringAttribute(IppTags.OperationAttributes, "document-format", "application/octet-stream")

            Dim rec As PrintJobRecord = _jobManager.CreateJob(printer.TargetPrinterName, jobName, user, docFormat)
            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            WriteJobAttributesGroup(w, rec, printerUri)

            Return w.ToByteArray()

        End Function

        Private Function HandleSendDocument(req As IppRequest, printerUri As String) As Byte()

            Dim jobId As Integer = req.GetIntAttribute(IppTags.OperationAttributes, "job-id", -1)
            Dim docName As String = req.GetStringAttribute(IppTags.OperationAttributes, "document-name", String.Empty)
            Dim docFormat As String = req.GetStringAttribute(IppTags.OperationAttributes, "document-format", String.Empty)

            Dim errMsg As String = String.Empty
            Dim rec As PrintJobRecord = _jobManager.SubmitDocument(jobId, req.DocumentData, docName, docFormat, errMsg)

            If rec Is Nothing Then
                Dim notFound As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.ClientErrorNotFound, req.RequestId)
                notFound.WriteString(IppTags.TextWithoutLanguage, "status-message", "Job ID not found: " & jobId.ToString())
                Return notFound.ToByteArray()
            End If

            Dim statusCode As UShort = If(errMsg.Length = 0, IppStatusCodes.SuccessfulOk, IppStatusCodes.ServerErrorInternalError)
            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, statusCode, req.RequestId)

            If errMsg.Length > 0 Then
                w.WriteString(IppTags.TextWithoutLanguage, "status-message", errMsg)
            End If

            WriteJobAttributesGroup(w, rec, printerUri)
            Return w.ToByteArray()

        End Function

        Private Function HandleGetJobAttributes(req As IppRequest, printerUri As String) As Byte()

            Dim jobId As Integer = req.GetIntAttribute(IppTags.OperationAttributes, "job-id", -1)

            If jobId <= 0 Then

                Dim jobUri As String = req.GetStringAttribute(IppTags.OperationAttributes, "job-uri", String.Empty)
                Dim slash As Integer = jobUri.LastIndexOf("/"c)

                If slash >= 0 Then
                    Integer.TryParse(jobUri.Substring(slash + 1), jobId)
                End If

            End If

            Dim rec As PrintJobRecord = _jobManager.GetJobAndRefresh(jobId)

            If rec Is Nothing Then
                Dim notFound As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.ClientErrorNotFound, req.RequestId)
                notFound.WriteString(IppTags.TextWithoutLanguage, "status-message", "Job ID not found: " & jobId.ToString())
                Return notFound.ToByteArray()
            End If

            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            WriteJobAttributesGroup(w, rec, printerUri)
            Logger.Debug(String.Format("  -> Get-Job-Attributes response: job-id={0}, job-state={1} ({2})",
                                       rec.IppJobId, rec.IppState, rec.StateReason))
            Return w.ToByteArray()

        End Function

        Private Function HandleGetJobs(req As IppRequest, printerUri As String) As Byte()

            Dim whichJobs As String = req.GetStringAttribute(IppTags.OperationAttributes, "which-jobs", "not-completed")
            Dim limit As Integer = req.GetIntAttribute(IppTags.OperationAttributes, "limit", 50)
            Dim jobs As List(Of PrintJobRecord) = _jobManager.GetJobs(whichJobs, limit)

            Dim w As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            For Each rec As PrintJobRecord In jobs
                WriteJobAttributesGroup(w, rec, printerUri)
            Next

            Return w.ToByteArray()

        End Function

        Private Function HandleCancelJob(req As IppRequest) As Byte()

            Dim jobId As Integer = req.GetIntAttribute(IppTags.OperationAttributes, "job-id", -1)
            Dim errMsg As String = String.Empty

            If Not _jobManager.CancelJob(jobId, errMsg) Then
                Dim status As UShort = If(errMsg.Contains("not found"), IppStatusCodes.ClientErrorNotFound, IppStatusCodes.ClientErrorNotPossible)
                Dim errResp As New IppResponseWriter(req.VersionMajor, req.VersionMinor, status, req.RequestId)
                errResp.WriteString(IppTags.TextWithoutLanguage, "status-message", errMsg)
                Return errResp.ToByteArray()
            End If

            Dim ok As New IppResponseWriter(req.VersionMajor, req.VersionMinor, IppStatusCodes.SuccessfulOk, req.RequestId)

            Return ok.ToByteArray()

        End Function

        Private Sub WriteJobAttributesGroup(w As IppResponseWriter, rec As PrintJobRecord, printerUri As String)

            Dim jobUri As String = String.Format("{0}/jobs/{1}", printerUri.TrimEnd("/"c), rec.IppJobId)

            w.BeginGroup(IppTags.JobAttributes)
            w.WriteInt(IppTags.Integer, "job-id", rec.IppJobId)
            w.WriteString(IppTags.Uri, "job-uri", jobUri)
            w.WriteString(IppTags.Uri, "job-printer-uri", printerUri)
            w.WriteString(IppTags.NameWithoutLanguage, "job-name", rec.JobName)
            w.WriteString(IppTags.NameWithoutLanguage, "job-originating-user-name", rec.OriginatingUser)
            w.WriteInt(IppTags.Enum, "job-state", rec.IppState)
            w.WriteString(IppTags.Keyword, "job-state-reasons", rec.StateReason)

            Dim imps As Integer = If(rec.IppState = 9 AndAlso rec.ImpressionsCompleted = 0, 1, rec.ImpressionsCompleted)
            Dim kOctets As Integer = CInt(Math.Ceiling(rec.BytesReceived / 1024.0))

            w.WriteInt(IppTags.Integer, "job-impressions-completed", imps)
            w.WriteInt(IppTags.Integer, "job-media-sheets-completed", imps)
            w.WriteInt(IppTags.Integer, "job-k-octets", kOctets)
            w.WriteInt(IppTags.Integer, "job-k-octets-processed", If(rec.IppState = 9, kOctets, 0))
            w.WriteInt(IppTags.Integer, "job-printer-up-time", _jobManager.GetUpTimeSeconds())
            w.WriteInt(IppTags.Integer, "time-at-creation", rec.TimeAtCreationSeconds)
            w.WriteInt(IppTags.Integer, "time-at-processing", rec.TimeAtCreationSeconds)

            If rec.CompletedAtUtc.HasValue Then
                Dim completedUpTime As Integer = Math.Max(rec.TimeAtCreationSeconds, CInt((rec.CompletedAtUtc.Value - _jobManager.ServerStartTimeUtc).TotalSeconds))
                w.WriteInt(IppTags.Integer, "time-at-completed", completedUpTime)
            End If

            If rec.CompletedAtUtc.HasValue Then
                w.WriteDateTime("date-time-at-completed", rec.CompletedAtUtc.Value)
            End If

            w.WriteDateTime("date-time-at-creation", rec.CreatedAtUtc)

        End Sub

        Private Function ResolveMdnsHost() As String

            Dim rawHost As String = If(_settings IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(_settings.Hostname),
                                       _settings.Hostname,
                                       Environment.MachineName)
            Dim cleanHost As String = rawHost.Trim().ToLowerInvariant()

            If cleanHost.Length = 0 Then Return _advertisedIp
            If cleanHost.EndsWith(".local") Then Return cleanHost
            Return cleanHost & ".local"

        End Function

        Private Function BuildStatusHtml() As String

            Dim printersList As List(Of SharedPrinterEntry) = _printers
            Dim jobs As List(Of PrintJobRecord) = _jobManager.GetJobs("all", 25)
            Dim sb As New StringBuilder()

            sb.AppendLine("<!DOCTYPE html><html><head><meta charset='utf-8'><title>IPP Bridge Status</title>")
            sb.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#222}table{border-collapse:collapse;width:100%;max-width:1080px}th,td{border:1px solid #ccc;padding:8px;text-align:left}th{background:#f2f2f2}.badge{padding:2px 8px;border-radius:4px;background:#e8f0fe;color:#174ea6}</style></head><body>")

            Dim mdnsHost As String = ResolveMdnsHost()
            Dim isMulti As Boolean = (printersList IsNot Nothing AndAlso printersList.Count > 1)

            If isMulti Then

                sb.AppendFormat("<h1>IPP Bridge Printer ({0} shared printers)</h1>", printersList.Count)
                sb.AppendLine("<h2>Shared Printers</h2>")
                sb.AppendLine("<table><tr><th>Display Name</th><th>Windows Printer</th><th>IPP Endpoint</th><th>WSD Print Endpoint</th><th>State</th><th>Queued Jobs</th></tr>")

                For Each p As SharedPrinterEntry In printersList

                    Dim ps As PrinterStatusInfo = WinSpooler.GetPrinterStatus(p.TargetPrinterName)

                    sb.AppendFormat("<tr><td>{0}</td><td>{1}</td><td><code>ipp://{2}:{3}{4}</code></td><td><code>http://{2}:{3}{5}</code></td><td><span class='badge'>{6}</span> {7}</td><td>{8}</td></tr>",
                                    WebUtility.HtmlEncode(p.DisplayName),
                                    WebUtility.HtmlEncode(p.TargetPrinterName),
                                    WebUtility.HtmlEncode(mdnsHost), _settings.Port,
                                    WebUtility.HtmlEncode(p.ResourcePath),
                                    WebUtility.HtmlEncode(p.WsdPrintPath),
                                    ps.IppState,
                                    WebUtility.HtmlEncode(ps.StatusMessage),
                                    ps.QueuedJobs)
                Next

                sb.AppendLine("</table>")

                Dim aliasInfo As SharedPrinterEntry = _defaultAliasPrinter

                If aliasInfo IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(aliasInfo.TargetPrinterName) Then
                    sb.AppendFormat("<p style='margin-top:10px;color:#444'><b>Default Printer Redirect (not advertised):</b> <code>ipp://{0}:{1}{2}</code> &rarr; <b>{3}</b></p>",
                                    WebUtility.HtmlEncode(mdnsHost), _settings.Port,
                                    WebUtility.HtmlEncode(aliasInfo.ResourcePath),
                                    WebUtility.HtmlEncode(aliasInfo.TargetPrinterName))
                End If

            Else
                Dim singlePrinter As SharedPrinterEntry = ResolvePrinterForPath(String.Empty)
                Dim pStatus As PrinterStatusInfo = WinSpooler.GetPrinterStatus(singlePrinter.TargetPrinterName)

                sb.AppendFormat("<h1>{0}</h1>", WebUtility.HtmlEncode(singlePrinter.DisplayName))
                sb.AppendFormat("<p><b>IPP Endpoint:</b> <code>ipp://{0}:{1}{2}</code><br>", WebUtility.HtmlEncode(mdnsHost), _settings.Port, WebUtility.HtmlEncode(singlePrinter.ResourcePath))
                sb.AppendFormat("<b>WSD Print Endpoint:</b> <code>http://{0}:{1}{2}</code><br>", WebUtility.HtmlEncode(mdnsHost), _settings.Port, WebUtility.HtmlEncode(singlePrinter.WsdPrintPath))
                sb.AppendFormat("<b>Host Windows Printer:</b> {0}<br>", WebUtility.HtmlEncode(singlePrinter.TargetPrinterName))
                sb.AppendFormat("<b>Printer State:</b> <span class='badge'>{0}</span> ({1})<br>", pStatus.IppState, WebUtility.HtmlEncode(pStatus.StatusMessage))
                sb.AppendFormat("<b>State Reasons:</b> {0}<br>", WebUtility.HtmlEncode(String.Join(", ", pStatus.IppStateReasons.ToArray())))
                sb.AppendFormat("<b>Queued Jobs:</b> {0}</p>", pStatus.QueuedJobs)
            End If

            sb.AppendLine("<h2>Recent Jobs</h2>")

            If isMulti Then

                sb.AppendLine("<table><tr><th>IPP Job #</th><th>Win Spooler #</th><th>Windows Printer</th><th>Name</th><th>Format</th><th>Bytes</th><th>State</th><th>Reason</th></tr>")

                For Each j As PrintJobRecord In jobs
                    sb.AppendFormat("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td>{3}</td><td>{4}</td><td>{5:N0}</td><td>{6}</td><td>{7}</td></tr>",
                                    j.IppJobId, j.WindowsJobId, WebUtility.HtmlEncode(j.TargetPrinterName),
                                    WebUtility.HtmlEncode(j.JobName), WebUtility.HtmlEncode(j.DocumentFormat),
                                    j.BytesReceived, j.IppState, WebUtility.HtmlEncode(j.StateReason))
                Next

                If jobs.Count = 0 Then
                    sb.AppendLine("<tr><td colspan='8'>No jobs received yet.</td></tr>")
                End If

            Else

                sb.AppendLine("<table><tr><th>IPP Job #</th><th>Win Spooler #</th><th>Name</th><th>Format</th><th>Bytes</th><th>State</th><th>Reason</th></tr>")

                For Each j As PrintJobRecord In jobs
                    sb.AppendFormat("<tr><td>{0}</td><td>{1}</td><td>{2}</td><td>{3}</td><td>{4:N0}</td><td>{5}</td><td>{6}</td></tr>",
                                    j.IppJobId, j.WindowsJobId, WebUtility.HtmlEncode(j.JobName),
                                    WebUtility.HtmlEncode(j.DocumentFormat), j.BytesReceived, j.IppState,
                                    WebUtility.HtmlEncode(j.StateReason))
                Next

                If jobs.Count = 0 Then
                    sb.AppendLine("<tr><td colspan='7'>No jobs received yet.</td></tr>")
                End If

            End If

            sb.AppendLine("</table></body></html>")

            Return sb.ToString()

        End Function
    End Class
End Namespace
