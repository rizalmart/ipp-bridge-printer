Imports System.Collections.Generic
Imports System.IO
Imports System.Security
Imports System.Text
Imports System.Xml

Namespace IppServer

    Public Class WsPrintResponse
        Public Property StatusLine As String = "200 OK"
        Public Property ContentType As String = "application/soap+xml; charset=utf-8"
        Public Property BodyBytes As Byte() = New Byte() {}
    End Class

    ''' <summary>
    ''' Minimal WS-Print (wprt:) SOAP 1.2 handler wired to POST /wsd/print.
    ''' Advertises PostScript (1284_CID_MS_PS) so Windows can match Microsoft PS Class Driver
    ''' and routes print payloads into JobManager / PrintDispatcher (Ghostscript).
    ''' </summary>
    ''' 
    Public NotInheritable Class WsPrintHandler

        Private Const SoapNs As String = "http://www.w3.org/2003/05/soap-envelope"
        Private Const WsaNs As String = "http://schemas.xmlsoap.org/ws/2004/08/addressing"
        Private Const WseNs As String = "http://schemas.xmlsoap.org/ws/2004/08/eventing"
        Private Const WprtNs As String = "http://schemas.microsoft.com/windows/2006/08/wdp/print"

        Private Sub New()
        End Sub

        Public Shared Function HandleRequest(headers As Dictionary(Of String, String),
                                             rawBody As Byte(),
                                             settings As ServerSettings,
                                             targetPrinterName As String,
                                             jobManager As JobManager,
                                             advertisedIp As String) As WsPrintResponse
            Dim fallback As New SharedPrinterEntry()
            fallback.TargetPrinterName = targetPrinterName
            fallback.DisplayName = settings.DisplayName
            fallback.ServiceName = settings.ServiceName
            fallback.WsdPrintPath = "/wsd/print"
            fallback.Uuid = settings.Uuid
            fallback.ColorSupported = settings.ColorSupported
            Return HandleRequest(headers, rawBody, settings, fallback, jobManager, advertisedIp)
        End Function

        Public Shared Function HandleRequest(headers As Dictionary(Of String, String),
                                             rawBody As Byte(),
                                             settings As ServerSettings,
                                             printer As SharedPrinterEntry,
                                             jobManager As JobManager,
                                             advertisedIp As String) As WsPrintResponse

            Dim targetPrinterName As String = If(printer IsNot Nothing, printer.TargetPrinterName, settings.TargetPrinterName)
            Dim wsdPrintPath As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.WsdPrintPath), printer.WsdPrintPath, "/wsd/print")

            Dim resp As New WsPrintResponse()
            Dim contentType As String = String.Empty

            If headers IsNot Nothing Then
                headers.TryGetValue("Content-Type", contentType)
            End If

            Dim soapBytes As Byte() = rawBody
            Dim attachmentBytes As Byte() = Nothing

            If rawBody IsNot Nothing AndAlso rawBody.Length > 0 AndAlso
               Not String.IsNullOrEmpty(contentType) AndAlso
               contentType.IndexOf("multipart/related", StringComparison.OrdinalIgnoreCase) >= 0 Then

                Dim boundary As String = ExtractBoundary(contentType)

                If Not String.IsNullOrEmpty(boundary) Then
                    ParseMultipartRelated(rawBody, boundary, soapBytes, attachmentBytes)
                End If

            End If

            If soapBytes Is Nothing OrElse soapBytes.Length = 0 Then
                resp.StatusLine = "400 Bad Request"
                resp.BodyBytes = Encoding.UTF8.GetBytes(BuildSoapFault("soap:Sender", "Empty WS-Print SOAP body.", String.Empty))
                Return resp
            End If

            Dim doc As New XmlDocument()

            doc.XmlResolver = Nothing

            Try

                Dim xmlText As String = Encoding.UTF8.GetString(soapBytes).TrimStart(ChrW(&HFEFF))

                doc.LoadXml(xmlText)

            Catch ex As Exception

                Logger.Warn("WS-Print invalid XML: " & ex.Message)

                resp.StatusLine = "400 Bad Request"
                resp.BodyBytes = Encoding.UTF8.GetBytes(BuildSoapFault("soap:Sender", "Invalid XML: " & ex.Message, String.Empty))

                Return resp

            End Try

            Dim action As String = FindLocalElementText(doc, "Action")
            Dim msgId As String = FindLocalElementText(doc, "MessageID")
            Dim bodyAction As String = GetFirstBodyElementLocalName(doc)
            Dim opName As String = ResolveOperationName(action, bodyAction)

            Logger.Debug(String.Format("WS-Print op='{0}' (action='{1}', body='{2}', attachBytes={3})",
                                       opName, action, bodyAction, If(attachmentBytes IsNot Nothing, attachmentBytes.Length, 0)))

            Dim responseXml As String

            Select Case opName.ToLowerInvariant()
                Case "getprinterelements"
                    responseXml = HandleGetPrinterElements(doc, msgId, settings, printer)
                Case "validateprintticket"
                    responseXml = HandleValidatePrintTicket(msgId)
                Case "createprintjob"
                    responseXml = HandleCreatePrintJob(doc, msgId, targetPrinterName, jobManager)
                Case "senddocument"
                    responseXml = HandleSendDocument(doc, msgId, attachmentBytes, jobManager)
                Case "getjobelements"
                    responseXml = HandleGetJobElements(doc, msgId, jobManager)
                Case "getactivejobs"
                    responseXml = HandleGetJobsList(msgId, "not-completed", "GetActiveJobsResponse", jobManager)
                Case "getjobhistory"
                    responseXml = HandleGetJobsList(msgId, "completed", "GetJobHistoryResponse", jobManager)
                Case "canceljob"
                    responseXml = HandleCancelJob(doc, msgId, jobManager)
                Case "subscribe"
                    responseXml = HandleSubscribe(msgId, advertisedIp, settings.Port, wsdPrintPath)
                Case "renew"
                    responseXml = HandleRenew(msgId)
                Case "unsubscribe"
                    responseXml = HandleUnsubscribe(msgId)
                Case "getstatus"
                    responseXml = HandleGetStatus(msgId)
                Case Else
                    Logger.Warn("WS-Print unsupported operation: " & opName)
                    resp.StatusLine = "500 Internal Server Error"
                    responseXml = BuildSoapFault("soap:Receiver", "Unsupported WS-Print action: " & opName, msgId)
            End Select

            resp.BodyBytes = Encoding.UTF8.GetBytes(responseXml)

            Return resp

        End Function

        Private Shared Function ResolveOperationName(action As String, bodyLocalName As String) As String

            If Not String.IsNullOrEmpty(bodyLocalName) Then

                If bodyLocalName.EndsWith("Request", StringComparison.OrdinalIgnoreCase) Then
                    Return bodyLocalName.Substring(0, bodyLocalName.Length - "Request".Length)
                End If

                Return bodyLocalName

            End If

            If Not String.IsNullOrEmpty(action) Then

                Dim slashIdx As Integer = action.LastIndexOf("/"c)

                If slashIdx >= 0 AndAlso slashIdx < action.Length - 1 Then
                    Return action.Substring(slashIdx + 1)
                End If

                Return action

            End If

            Return String.Empty

        End Function

        Private Shared Function HandleGetPrinterElements(doc As XmlDocument,
                                                         relatesTo As String,
                                                         settings As ServerSettings,
                                                         printer As SharedPrinterEntry) As String
            Dim targetPrinterName As String = If(printer IsNot Nothing, printer.TargetPrinterName, settings.TargetPrinterName)
            Dim colorSupported As Boolean = If(printer IsNot Nothing, printer.ColorSupported, settings.ColorSupported)
            Dim dispName As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.DisplayName), printer.DisplayName, settings.DisplayName)
            Dim svcName As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.ServiceName), printer.ServiceName, settings.ServiceName)

            Dim requested As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            For Each n As XmlNode In doc.GetElementsByTagName("*")

                If String.Equals(n.LocalName, "Name", StringComparison.OrdinalIgnoreCase) Then

                    Dim val As String = n.InnerText.Trim()

                    If val.Length > 0 Then

                        Dim colonIdx As Integer = val.IndexOf(":"c)

                        If colonIdx >= 0 AndAlso colonIdx < val.Length - 1 Then
                            val = val.Substring(colonIdx + 1)
                        End If

                        requested.Add(val)

                    End If

                End If

            Next

            If requested.Count = 0 Then
                requested.Add("PrinterDescription")
                requested.Add("PrinterConfiguration")
                requested.Add("PrinterStatus")
                requested.Add("DefaultPrintTicket")
                requested.Add("PrinterCapabilities")
            End If

            Dim status As PrinterStatusInfo = WinSpooler.GetPrinterStatus(targetPrinterName)
            Dim wsdState As String = MapIppStateToWsPrint(status.IppState)
            Dim printerName As String = If(String.IsNullOrWhiteSpace(dispName), svcName, dispName)
            Dim model As String = If(String.IsNullOrWhiteSpace(settings.MakeAndModel), printerName, settings.MakeAndModel)
            Dim location As String = If(String.IsNullOrWhiteSpace(settings.Location), "Local Network", settings.Location)
            Dim info As String = If(String.IsNullOrWhiteSpace(settings.Info), model, settings.Info)

            Logger.Info(String.Format("WS-Print GetPrinterElements for '{0}' (elements={1})", printerName, String.Join(",", requested)))

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/GetPrinterElementsResponse", relatesTo)
            sb.Append("<soap:Body><wprt:GetPrinterElementsResponse><wprt:PrinterElements>")

            If requested.Contains("PrinterDescription") Then

                sb.Append("<wprt:ElementData Name=""wprt:PrinterDescription"" Valid=""true"">")
                sb.Append("<wprt:PrinterDescription>")
                sb.AppendFormat("<wprt:ColorSupported>{0}</wprt:ColorSupported>", If(colorSupported, "true", "false"))
                Dim safeDes As String = Sanitize1284Value(printerName, "IPP Bridge PostScript Printer")
                Dim deviceId As String = "MFG:Generic;MDL:PostScript Printer;CMD:POSTSCRIPT,PS,PDF;CLS:PRINTER;CID:MS_PS;DES:" & safeDes & ";"
                sb.AppendFormat("<wprt:DeviceId>{0}</wprt:DeviceId>", XmlEsc(deviceId))
                sb.Append("<wprt:MultipleDocumentJobsSupported>false</wprt:MultipleDocumentJobsSupported>")
                sb.Append("<wprt:PagesPerMinute>10</wprt:PagesPerMinute>")

                If colorSupported Then
                    sb.Append("<wprt:PagesPerMinuteColor>10</wprt:PagesPerMinuteColor>")
                End If

                sb.AppendFormat("<wprt:PrinterName xml:lang=""en"">{0}</wprt:PrinterName>", XmlEsc(printerName))
                sb.AppendFormat("<wprt:PrinterInfo xml:lang=""en"">{0}</wprt:PrinterInfo>", XmlEsc(info))
                sb.AppendFormat("<wprt:PrinterLocation xml:lang=""en"">{0}</wprt:PrinterLocation>", XmlEsc(location))
                sb.Append("</wprt:PrinterDescription>")
                sb.Append("</wprt:ElementData>")

            End If

            If requested.Contains("PrinterConfiguration") Then

                sb.Append("<wprt:ElementData Name=""wprt:PrinterConfiguration"" Valid=""true"">")
                sb.Append("<wprt:PrinterConfiguration>")
                sb.Append("<wprt:PrinterEventRate>10</wprt:PrinterEventRate>")
                sb.Append("<wprt:OutputBins><wprt:OutputBinEntry Name=""FaceUp""><wprt:Removed>false</wprt:Removed></wprt:OutputBinEntry></wprt:OutputBins>")
                sb.Append("<wprt:InputBins><wprt:InputBinEntry Name=""AutoSelect""><wprt:FeedDirection>ShortEdgeFirst</wprt:FeedDirection><wprt:MediaSize>iso_a4_210x297mm</wprt:MediaSize><wprt:MediaType>stationery</wprt:MediaType><wprt:Level>100</wprt:Level><wprt:Capacity>100</wprt:Capacity></wprt:InputBinEntry></wprt:InputBins>")
                sb.Append("</wprt:PrinterConfiguration>")
                sb.Append("</wprt:ElementData>")

            End If

            If requested.Contains("PrinterStatus") Then

                sb.Append("<wprt:ElementData Name=""wprt:PrinterStatus"" Valid=""true"">")
                sb.Append("<wprt:PrinterStatus>")
                sb.AppendFormat("<wprt:PrinterCurrentTime>{0}</wprt:PrinterCurrentTime>", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
                sb.AppendFormat("<wprt:PrinterState>{0}</wprt:PrinterState>", wsdState)
                sb.Append("<wprt:PrinterPrimaryStateReason>None</wprt:PrinterPrimaryStateReason>")
                sb.Append("<wprt:PrinterStateReasons><wprt:PrinterStateReason>None</wprt:PrinterStateReason></wprt:PrinterStateReasons>")
                sb.AppendFormat("<wprt:QueuedJobCount>{0}</wprt:QueuedJobCount>", status.QueuedJobs)
                sb.Append("<wprt:ActiveCondition/>")
                sb.Append("</wprt:PrinterStatus>")
                sb.Append("</wprt:ElementData>")

            End If

            If requested.Contains("DefaultPrintTicket") Then

                sb.Append("<wprt:ElementData Name=""wprt:DefaultPrintTicket"" Valid=""true"">")
                sb.Append("<wprt:DefaultPrintTicket>")
                AppendDefaultPrintTicketInner(sb, settings)
                sb.Append("</wprt:DefaultPrintTicket>")
                sb.Append("</wprt:ElementData>")

            End If

            If requested.Contains("PrinterCapabilities") Then

                sb.Append("<wprt:ElementData Name=""wprt:PrinterCapabilities"" Valid=""true"">")
                sb.Append("<wprt:PrinterCapabilities>")
                sb.Append("<wprt:JobValues>")
                sb.Append("<wprt:JobProcessing>")
                sb.Append("<wprt:Copies><wprt:MinValue>1</wprt:MinValue><wprt:MaxValue>" & If(settings.CopiesSupported, "99", "1") & "</wprt:MaxValue></wprt:Copies>")
                sb.Append("<wprt:JobFinishings><wprt:Collate>false</wprt:Collate></wprt:JobFinishings>")
                sb.Append("<wprt:Priority><wprt:MinValue>1</wprt:MinValue><wprt:MaxValue>100</wprt:MaxValue></wprt:Priority>")
                sb.Append("</wprt:JobProcessing>")
                sb.Append("</wprt:JobValues>")
                sb.Append("<wprt:DocumentValues>")
                sb.Append("<wprt:DocumentDescription>")
                sb.Append("<wprt:Format>")
                sb.Append("<wprt:AllowedValue>application/postscript</wprt:AllowedValue>")
                sb.Append("<wprt:AllowedValue>application/pdf</wprt:AllowedValue>")
                sb.Append("<wprt:AllowedValue>text/plain</wprt:AllowedValue>")
                sb.Append("<wprt:AllowedValue>application/octet-stream</wprt:AllowedValue>")
                sb.Append("</wprt:Format>")
                sb.Append("<wprt:Compression><wprt:AllowedValue>None</wprt:AllowedValue></wprt:Compression>")
                sb.Append("</wprt:DocumentDescription>")
                sb.Append("<wprt:DocumentProcessing>")
                sb.Append("<wprt:MediaSizeName>")

                For Each media As String In settings.MediaSupported
                    sb.AppendFormat("<wprt:AllowedValue>{0}</wprt:AllowedValue>", XmlEsc(media))
                Next

                sb.Append("</wprt:MediaSizeName>")
                sb.Append("<wprt:MediaType><wprt:AllowedValue>stationery</wprt:AllowedValue></wprt:MediaType>")
                sb.Append("<wprt:NumberUp><wprt:PagesPerSheet><wprt:AllowedValue>1</wprt:AllowedValue></wprt:PagesPerSheet></wprt:NumberUp>")
                sb.Append("<wprt:Orientation><wprt:AllowedValue>Portrait</wprt:AllowedValue><wprt:AllowedValue>Landscape</wprt:AllowedValue></wprt:Orientation>")
                sb.Append("<wprt:PrintQuality><wprt:AllowedValue>Draft</wprt:AllowedValue><wprt:AllowedValue>Normal</wprt:AllowedValue><wprt:AllowedValue>High</wprt:AllowedValue></wprt:PrintQuality>")
                sb.Append("<wprt:Resolution><wprt:AllowedValue><wprt:Width>300</wprt:Width><wprt:Height>300</wprt:Height></wprt:AllowedValue><wprt:AllowedValue><wprt:Width>600</wprt:Width><wprt:Height>600</wprt:Height></wprt:AllowedValue></wprt:Resolution>")
                sb.Append("<wprt:Sides><wprt:AllowedValue>OneSided</wprt:AllowedValue>")

                If settings.DuplexSupported Then
                    sb.Append("<wprt:AllowedValue>TwoSidedLongEdge</wprt:AllowedValue><wprt:AllowedValue>TwoSidedShortEdge</wprt:AllowedValue>")
                End If

                sb.Append("</wprt:Sides>")
                sb.Append("</wprt:DocumentProcessing>")
                sb.Append("</wprt:DocumentValues>")
                sb.Append("</wprt:PrinterCapabilities>")
                sb.Append("</wprt:ElementData>")

            End If

            sb.Append("</wprt:PrinterElements></wprt:GetPrinterElementsResponse></soap:Body></soap:Envelope>")
            Return sb.ToString()
        End Function

        Private Shared Sub AppendDefaultPrintTicketInner(sb As StringBuilder, settings As ServerSettings)

            sb.Append("<wprt:JobDescription>")
            sb.Append("<wprt:JobName>Untitled</wprt:JobName>")
            sb.Append("<wprt:JobOriginatingUserName>anonymous</wprt:JobOriginatingUserName>")
            sb.Append("</wprt:JobDescription>")
            sb.Append("<wprt:JobProcessing>")
            sb.Append("<wprt:Copies>1</wprt:Copies>")
            sb.Append("<wprt:Priority>50</wprt:Priority>")
            sb.Append("</wprt:JobProcessing>")
            sb.Append("<wprt:DocumentProcessing>")
            sb.AppendFormat("<wprt:MediaSizeName>{0}</wprt:MediaSizeName>", XmlEsc(settings.MediaDefault))
            sb.Append("<wprt:MediaType>stationery</wprt:MediaType>")
            sb.Append("<wprt:NumberUp><wprt:PagesPerSheet>1</wprt:PagesPerSheet><wprt:Direction>RightDown</wprt:Direction></wprt:NumberUp>")
            sb.Append("<wprt:Orientation>Portrait</wprt:Orientation>")
            sb.Append("<wprt:PrintQuality>Normal</wprt:PrintQuality>")
            sb.Append("<wprt:Resolution><wprt:Width>300</wprt:Width><wprt:Height>300</wprt:Height></wprt:Resolution>")
            sb.Append("<wprt:Sides>OneSided</wprt:Sides>")
            sb.Append("</wprt:DocumentProcessing>")

        End Sub

        Private Shared Function HandleValidatePrintTicket(relatesTo As String) As String

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/ValidatePrintTicketResponse", relatesTo)
            sb.Append("<soap:Body><wprt:ValidatePrintTicketResponse><wprt:ValidationInfo><wprt:ValidTicket>true</wprt:ValidTicket></wprt:ValidationInfo></wprt:ValidatePrintTicketResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleCreatePrintJob(doc As XmlDocument,
                                                     relatesTo As String,
                                                     targetPrinterName As String,
                                                     jobManager As JobManager) As String

            Dim jobName As String = FindLocalElementText(doc, "JobName")
            Dim user As String = FindLocalElementText(doc, "JobOriginatingUserName")
            Dim rec As PrintJobRecord = jobManager.CreateJob(targetPrinterName, jobName, user, "application/postscript")

            Logger.Info(String.Format("WS-Print CreatePrintJob -> Job #{0} ('{1}', user='{2}')", rec.IppJobId, rec.JobName, rec.OriginatingUser))

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/CreatePrintJobResponse", relatesTo)
            sb.Append("<soap:Body><wprt:CreatePrintJobResponse>")
            sb.AppendFormat("<wprt:JobId>{0}</wprt:JobId>", rec.IppJobId)
            sb.AppendFormat("<wprt:JobCreatedTime>{0}</wprt:JobCreatedTime>", rec.CreatedAtUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            sb.Append("</wprt:CreatePrintJobResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleSendDocument(doc As XmlDocument,
                                                   relatesTo As String,
                                                   attachmentBytes As Byte(),
                                                   jobManager As JobManager) As String

            Dim jobIdStr As String = FindLocalElementText(doc, "JobId")
            Dim jobId As Integer = 0

            If Not Integer.TryParse(jobIdStr, jobId) OrElse jobId <= 0 Then
                Return BuildSoapFault("soap:Sender", "Missing or invalid JobId in SendDocument.", relatesTo)
            End If

            Dim docName As String = FindLocalElementText(doc, "DocumentName")
            Dim docFormat As String = FindLocalElementText(doc, "Format")

            If String.IsNullOrWhiteSpace(docFormat) Then
                docFormat = "application/postscript"
            End If

            Dim payload As Byte() = attachmentBytes

            If payload Is Nothing OrElse payload.Length = 0 Then

                Dim base64Data As String = FindLocalElementText(doc, "DocumentData")

                If Not String.IsNullOrWhiteSpace(base64Data) Then
                    Try
                        payload = Convert.FromBase64String(base64Data.Trim())
                    Catch ex As Exception
                        Return BuildSoapFault("soap:Sender", "Invalid base64 DocumentData: " & ex.Message, relatesTo)
                    End Try
                End If

            End If

            Dim errMsg As String = String.Empty
            Dim rec As PrintJobRecord = jobManager.SubmitDocument(jobId, payload, docName, docFormat, errMsg)

            If rec Is Nothing Then
                Return BuildSoapFault("soap:Receiver", If(errMsg.Length > 0, errMsg, "Job not found."), relatesTo)
            End If

            If errMsg.Length > 0 Then
                Logger.Warn(String.Format("WS-Print SendDocument Job #{0} error: {1}", jobId, errMsg))
            End If

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/SendDocumentResponse", relatesTo)
            sb.Append("<soap:Body><wprt:SendDocumentResponse/></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleGetJobElements(doc As XmlDocument, relatesTo As String, jobManager As JobManager) As String

            Dim jobIdStr As String = FindLocalElementText(doc, "JobId")
            Dim jobId As Integer = 0

            If Not Integer.TryParse(jobIdStr, jobId) OrElse jobId <= 0 Then
                Return BuildSoapFault("soap:Sender", "Missing or invalid JobId.", relatesTo)
            End If

            Dim rec As PrintJobRecord = jobManager.GetJobAndRefresh(jobId)

            If rec Is Nothing Then
                Return BuildSoapFault("soap:Sender", "Job not found.", relatesTo)
            End If

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/GetJobElementsResponse", relatesTo)
            sb.Append("<soap:Body><wprt:GetJobElementsResponse><wprt:JobElements>")
            sb.Append("<wprt:ElementData Name=""wprt:JobStatus"" Valid=""true"">")
            AppendJobStatusXml(sb, rec)
            sb.Append("</wprt:ElementData>")
            sb.Append("</wprt:JobElements></wprt:GetJobElementsResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleGetJobsList(relatesTo As String,
                                                  whichJobs As String,
                                                  responseElement As String,
                                                  jobManager As JobManager) As String

            Dim jobs As List(Of PrintJobRecord) = jobManager.GetJobs(whichJobs, 50)
            Dim containerName As String = If(whichJobs = "not-completed", "ActiveJobs", "JobHistory")
            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/" & responseElement, relatesTo)
            sb.AppendFormat("<soap:Body><wprt:{0}><wprt:{1}>", responseElement, containerName)

            For Each rec As PrintJobRecord In jobs
                sb.Append("<wprt:JobSummary>")
                sb.AppendFormat("<wprt:JobId>{0}</wprt:JobId>", rec.IppJobId)
                sb.AppendFormat("<wprt:JobState>{0}</wprt:JobState>", MapIppJobStateToWsPrint(rec.IppState))
                sb.AppendFormat("<wprt:JobName>{0}</wprt:JobName>", XmlEsc(rec.JobName))
                sb.AppendFormat("<wprt:JobOriginatingUserName>{0}</wprt:JobOriginatingUserName>", XmlEsc(rec.OriginatingUser))
                sb.AppendFormat("<wprt:KOctetsProcessed>{0}</wprt:KOctetsProcessed>", Math.Max(0L, rec.BytesReceived \ 1024L))
                sb.AppendFormat("<wprt:MediaSheetsCompleted>{0}</wprt:MediaSheetsCompleted>", rec.ImpressionsCompleted)
                sb.AppendFormat("<wprt:NumberOfDocuments>{0}</wprt:NumberOfDocuments>", If(rec.DocumentSubmitted, 1, 0))
                sb.Append("</wprt:JobSummary>")
            Next

            sb.AppendFormat("</wprt:{1}></wprt:{0}></soap:Body></soap:Envelope>", responseElement, containerName)

            Return sb.ToString()

        End Function

        Private Shared Function HandleCancelJob(doc As XmlDocument, relatesTo As String, jobManager As JobManager) As String

            Dim jobIdStr As String = FindLocalElementText(doc, "JobId")
            Dim jobId As Integer = 0

            If Not Integer.TryParse(jobIdStr, jobId) OrElse jobId <= 0 Then
                Return BuildSoapFault("soap:Sender", "Missing or invalid JobId.", relatesTo)
            End If

            Dim errMsg As String = String.Empty

            jobManager.CancelJob(jobId, errMsg)

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WprtNs & "/CancelJobResponse", relatesTo)
            sb.Append("<soap:Body><wprt:CancelJobResponse/></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleSubscribe(relatesTo As String, advertisedIp As String, port As Integer, wsdPrintPath As String) As String

            Dim subUuid As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim subMgrAddr As String = String.Format("http://{0}:{1}{2}", advertisedIp, port, wsdPrintPath)
            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WseNs & "/SubscribeResponse", relatesTo)
            sb.Append("<soap:Body><wse:SubscribeResponse>")
            sb.Append("<wse:SubscriptionManager>")
            sb.AppendFormat("<wsa:Address>{0}</wsa:Address>", XmlEsc(subMgrAddr))
            sb.AppendFormat("<wsa:ReferenceParameters><wse:Identifier>{0}</wse:Identifier></wsa:ReferenceParameters>", XmlEsc(subUuid))
            sb.Append("</wse:SubscriptionManager>")
            sb.Append("<wse:Expires>PT1H</wse:Expires>")
            sb.Append("</wse:SubscribeResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleRenew(relatesTo As String) As String

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WseNs & "/RenewResponse", relatesTo)
            sb.Append("<soap:Body><wse:RenewResponse><wse:Expires>PT1H</wse:Expires></wse:RenewResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleUnsubscribe(relatesTo As String) As String

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WseNs & "/UnsubscribeResponse", relatesTo)
            sb.Append("<soap:Body/></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Function HandleGetStatus(relatesTo As String) As String

            Dim sb As New StringBuilder()

            AppendSoapHeader(sb, WseNs & "/GetStatusResponse", relatesTo)
            sb.Append("<soap:Body><wse:GetStatusResponse><wse:Expires>PT1H</wse:Expires></wse:GetStatusResponse></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Shared Sub AppendJobStatusXml(sb As StringBuilder, rec As PrintJobRecord)

            sb.Append("<wprt:JobStatus>")
            sb.AppendFormat("<wprt:JobId>{0}</wprt:JobId>", rec.IppJobId)
            sb.AppendFormat("<wprt:JobState>{0}</wprt:JobState>", MapIppJobStateToWsPrint(rec.IppState))
            sb.Append("<wprt:JobStateReasons><wprt:JobStateReason>None</wprt:JobStateReason></wprt:JobStateReasons>")
            sb.AppendFormat("<wprt:KOctetsProcessed>{0}</wprt:KOctetsProcessed>", Math.Max(0L, rec.BytesReceived \ 1024L))
            sb.AppendFormat("<wprt:MediaSheetsCompleted>{0}</wprt:MediaSheetsCompleted>", rec.ImpressionsCompleted)
            sb.AppendFormat("<wprt:NumberOfDocuments>{0}</wprt:NumberOfDocuments>", If(rec.DocumentSubmitted, 1, 0))
            sb.AppendFormat("<wprt:JobCreatedTime>{0}</wprt:JobCreatedTime>", rec.CreatedAtUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"))

            If rec.CompletedAtUtc.HasValue Then
                sb.AppendFormat("<wprt:JobCompletedTime>{0}</wprt:JobCompletedTime>", rec.CompletedAtUtc.Value.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            End If

            sb.Append("</wprt:JobStatus>")

        End Sub


        Private Shared Function Sanitize1284Value(raw As String, fallback As String) As String

            Dim s As String = If(raw, String.Empty).Replace(";", " ").Replace(":", " ").Trim()

            While s.Contains("  ")
                s = s.Replace("  ", " ")
            End While

            If s.Length = 0 Then Return fallback
            If s.Length > 64 Then s = s.Substring(0, 64).TrimEnd()
            Return s

        End Function

        Private Shared Function MapIppStateToWsPrint(ippState As Integer) As String
            Select Case ippState
                Case 4
                    Return "Processing"
                Case 5
                    Return "Stopped"
                Case Else
                    Return "Idle"
            End Select
        End Function

        Private Shared Function MapIppJobStateToWsPrint(ippState As Integer) As String
            Select Case ippState
                Case 3
                    Return "Pending"
                Case 4
                    Return "PendingHeld"
                Case 5
                    Return "Processing"
                Case 6
                    Return "ProcessingStopped"
                Case 7
                    Return "Canceled"
                Case 8
                    Return "Aborted"
                Case 9
                    Return "Completed"
                Case Else
                    Return "Unknown"
            End Select
        End Function

        Private Shared Sub AppendSoapHeader(sb As StringBuilder, action As String, relatesTo As String)

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.AppendFormat("<soap:Envelope xmlns:soap=""{0}"" xmlns:wsa=""{1}"" xmlns:wse=""{2}"" xmlns:wprt=""{3}"">",
                            SoapNs, WsaNs, WseNs, WprtNs)
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>")
            sb.AppendFormat("<wsa:Action>{0}</wsa:Action>", XmlEsc(action))
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))

            If Not String.IsNullOrEmpty(relatesTo) Then
                sb.AppendFormat("<wsa:RelatesTo>{0}</wsa:RelatesTo>", XmlEsc(relatesTo))
            End If

            sb.Append("</soap:Header>")

        End Sub

        Private Shared Function BuildSoapFault(code As String, reason As String, relatesTo As String) As String
            Dim sb As New StringBuilder()
            AppendSoapHeader(sb, "http://www.w3.org/2005/08/addressing/soap/fault", relatesTo)
            sb.Append("<soap:Body><soap:Fault>")
            sb.AppendFormat("<soap:Code><soap:Value>{0}</soap:Value></soap:Code>", XmlEsc(code))
            sb.AppendFormat("<soap:Reason><soap:Text xml:lang=""en"">{0}</soap:Text></soap:Reason>", XmlEsc(reason))
            sb.Append("</soap:Fault></soap:Body></soap:Envelope>")
            Return sb.ToString()
        End Function

        Private Shared Function GetFirstBodyElementLocalName(doc As XmlDocument) As String

            Dim nodes As XmlNodeList = doc.GetElementsByTagName("*")

            For Each n As XmlNode In nodes

                If String.Equals(n.LocalName, "Body", StringComparison.OrdinalIgnoreCase) Then
                    For Each child As XmlNode In n.ChildNodes
                        If child.NodeType = XmlNodeType.Element Then
                            Return child.LocalName
                        End If
                    Next
                End If

            Next

            Return String.Empty

        End Function

        Private Shared Function FindLocalElementText(doc As XmlDocument, localName As String) As String

            Dim nodes As XmlNodeList = doc.GetElementsByTagName("*")

            For Each n As XmlNode In nodes
                If String.Equals(n.LocalName, localName, StringComparison.OrdinalIgnoreCase) Then
                    Return n.InnerText.Trim()
                End If
            Next

            Return String.Empty

        End Function

        Private Shared Function XmlEsc(value As String) As String
            If String.IsNullOrEmpty(value) Then Return String.Empty
            Return SecurityElement.Escape(value)
        End Function

        Private Shared Function ExtractBoundary(contentType As String) As String

            Dim parts() As String = contentType.Split(";"c)

            For Each p As String In parts

                Dim t As String = p.Trim()

                If t.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase) Then
                    Return t.Substring("boundary=".Length).Trim().Trim(""""c)
                End If

            Next

            Return String.Empty

        End Function

        ''' <summary>
        ''' Parses a MIME multipart/related (MTOM/XOP) body into the XML SOAP part and the first binary attachment part.
        ''' </summary>
        ''' 
        Private Shared Sub ParseMultipartRelated(body As Byte(), boundary As String, ByRef soapPart As Byte(), ByRef attachPart As Byte())

            soapPart = Nothing
            attachPart = Nothing

            Dim delimBytes() As Byte = Encoding.ASCII.GetBytes("--" & boundary)
            Dim headerSep() As Byte = New Byte() {13, 10, 13, 10}
            Dim altHeaderSep() As Byte = New Byte() {10, 10}

            Dim pos As Integer = IndexOfBytes(body, delimBytes, 0)

            While pos >= 0

                Dim partStart As Integer = pos + delimBytes.Length

                If partStart + 1 < body.Length AndAlso body(partStart) = CByte(AscW("-"c)) AndAlso body(partStart + 1) = CByte(AscW("-"c)) Then
                    Exit While
                End If

                If partStart + 1 < body.Length AndAlso body(partStart) = 13 AndAlso body(partStart + 1) = 10 Then
                    partStart += 2
                ElseIf partStart < body.Length AndAlso body(partStart) = 10 Then
                    partStart += 1
                End If

                Dim nextPos As Integer = IndexOfBytes(body, delimBytes, partStart)
                Dim partEnd As Integer = If(nextPos >= 0, nextPos, body.Length)

                If partEnd >= 2 AndAlso body(partEnd - 2) = 13 AndAlso body(partEnd - 1) = 10 Then
                    partEnd -= 2
                ElseIf partEnd >= 1 AndAlso body(partEnd - 1) = 10 Then
                    partEnd -= 1
                End If

                Dim sepLen As Integer = 4
                Dim hdrEnd As Integer = IndexOfBytes(body, headerSep, partStart)

                If hdrEnd < 0 OrElse hdrEnd > partEnd Then
                    hdrEnd = IndexOfBytes(body, altHeaderSep, partStart)
                    sepLen = 2
                End If

                If hdrEnd >= partStart AndAlso hdrEnd + sepLen <= partEnd Then

                    Dim hdrText As String = Encoding.ASCII.GetString(body, partStart, hdrEnd - partStart)
                    Dim dataStart As Integer = hdrEnd + sepLen
                    Dim dataLen As Integer = partEnd - dataStart

                    If dataLen > 0 Then

                        Dim chunk(dataLen - 1) As Byte

                        System.Buffer.BlockCopy(body, dataStart, chunk, 0, dataLen)

                        Dim lowerHdr As String = hdrText.ToLowerInvariant()

                        If soapPart Is Nothing AndAlso (lowerHdr.Contains("application/xop+xml") OrElse lowerHdr.Contains("application/soap+xml") OrElse lowerHdr.Contains("text/xml")) Then
                            soapPart = chunk
                        ElseIf attachPart Is Nothing Then
                            attachPart = chunk
                        End If

                    End If

                End If

                If nextPos < 0 Then Exit While

                pos = nextPos

            End While

        End Sub

        Private Shared Function IndexOfBytes(haystack As Byte(), needle As Byte(), startIndex As Integer) As Integer

            If haystack Is Nothing OrElse needle Is Nothing OrElse needle.Length = 0 OrElse startIndex < 0 Then
                Return -1
            End If

            Dim maxStart As Integer = haystack.Length - needle.Length

            For i As Integer = startIndex To maxStart

                Dim match As Boolean = True

                For j As Integer = 0 To needle.Length - 1
                    If haystack(i + j) <> needle(j) Then
                        match = False
                        Exit For
                    End If
                Next

                If match Then Return i

            Next

            Return -1

        End Function

    End Class

End Namespace
