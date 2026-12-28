Imports System.Net
Imports System.Net.NetworkInformation
Imports System.Net.Sockets
Imports System.Security
Imports System.Threading
Imports System.Xml

Namespace IppServer

    Public Class WsdResponder

        Private Shared ReadOnly MulticastIp As IPAddress = IPAddress.Parse("239.255.255.250")
        Private Const WsdPort As Integer = 3702

        Private Class WsdPrinterEndpoint
            Public Property Printer As SharedPrinterEntry
            Public Property EndpointUuid As String
            Public Property XAddr As String
            Public Property PrintAddr As String
        End Class

        Private ReadOnly _settings As ServerSettings
        Private ReadOnly _ipAddress As IPAddress
        Private ReadOnly _endpoints As New List(Of WsdPrinterEndpoint)()
        Private _udp As UdpClient
        Private _running As Boolean = False
        Private _listenThread As Thread
        Private _announceTimer As Timer
        Private _instanceId As Long = 1
        Private _messageNumber As Integer = 0
        Private _lastProbeLogUtc As DateTime = DateTime.MinValue
        Private _lastProbeHelloUtc As DateTime = DateTime.MinValue

        Public Sub New(settings As ServerSettings, advertiseIp As IPAddress)
            Me.New(settings, advertiseIp, Nothing)
        End Sub

        Public Sub New(settings As ServerSettings, advertiseIp As IPAddress, printers As List(Of SharedPrinterEntry))

            _settings = settings
            _ipAddress = advertiseIp

            Dim effectiveList As New List(Of SharedPrinterEntry)()

            If printers IsNot Nothing AndAlso printers.Count > 0 Then
                effectiveList.AddRange(printers)
            Else
                Dim fallback As New SharedPrinterEntry()
                fallback.TargetPrinterName = settings.TargetPrinterName
                fallback.ResourcePath = settings.ResourcePath
                fallback.WsdDevicePath = "/wsd/device"
                fallback.WsdPrintPath = "/wsd/print"
                fallback.DisplayName = settings.DisplayName
                fallback.ServiceName = settings.ServiceName
                fallback.Uuid = settings.Uuid
                fallback.ColorSupported = settings.ColorSupported
                effectiveList.Add(fallback)
            End If

            For Each p As SharedPrinterEntry In effectiveList
                Dim devPath As String = If(String.IsNullOrWhiteSpace(p.WsdDevicePath), "/wsd/device", p.WsdDevicePath)
                Dim prtPath As String = If(String.IsNullOrWhiteSpace(p.WsdPrintPath), "/wsd/print", p.WsdPrintPath)
                Dim ep As New WsdPrinterEndpoint()
                ep.Printer = p
                ep.EndpointUuid = "urn:uuid:" & p.Uuid
                Dim wsdHost As String = ResolveWsdHost(settings, advertiseIp.ToString())
                ep.XAddr = String.Format("http://{0}:{1}{2}", wsdHost, settings.Port, devPath)
                ep.PrintAddr = String.Format("http://{0}:{1}{2}", wsdHost, settings.Port, prtPath)
                _endpoints.Add(ep)
            Next

            ' Unix epoch seconds so Windows treats restarts as newer AppSequence instances
            _instanceId = CLng((DateTime.UtcNow - New DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds)

        End Sub

        Public Sub Start()

            If Not _settings.EnableWsd Then
                Logger.Info("WSD (WS-Discovery) is disabled in INI configuration.")
                Return
            End If

            If _running Then Return

            Try

                _udp = New UdpClient()
                _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, True)
                _udp.ExclusiveAddressUse = False
                _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, True)
                _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4)
                _udp.Client.Bind(New IPEndPoint(IPAddress.Any, WsdPort))

                Dim ipBytes() As Byte = _ipAddress.GetAddressBytes()

                _udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ipBytes)

                Dim joinedAny As Boolean = False

                Try
                    For Each ni As NetworkInterface In NetworkInterface.GetAllNetworkInterfaces()

                        If ni.OperationalStatus <> OperationalStatus.Up Then Continue For
                        If ni.NetworkInterfaceType = NetworkInterfaceType.Loopback OrElse ni.NetworkInterfaceType = NetworkInterfaceType.Tunnel Then Continue For

                        For Each uni As UnicastIPAddressInformation In ni.GetIPProperties().UnicastAddresses

                            If uni.Address.AddressFamily = AddressFamily.InterNetwork AndAlso Not IPAddress.IsLoopback(uni.Address) Then
                                Try
                                    _udp.JoinMulticastGroup(MulticastIp, uni.Address)
                                    joinedAny = True
                                    Logger.Debug("WSD joined multicast group on " & ni.Name & " (" & uni.Address.ToString() & ")")
                                Catch
                                End Try
                            End If

                        Next

                    Next
                Catch
                End Try

                If Not joinedAny Then
                    _udp.JoinMulticastGroup(MulticastIp, _ipAddress)
                End If

                _running = True
                _listenThread = New Thread(AddressOf ListenLoop)
                _listenThread.IsBackground = True
                _listenThread.Name = "WsdListenLoop"
                _listenThread.Start()

                ' Send an initial startup Hello burst (0s, 2s) and refresh every 45s instead of 5 minutes.
                ThreadPool.QueueUserWorkItem(Sub(state As Object)
                                                 SendStartupHelloBurst()
                                             End Sub)
                _announceTimer = New Timer(AddressOf OnAnnounceTimer, Nothing, 45000, 45000)

                If _endpoints.Count = 1 Then
                    Logger.Info(String.Format("WSD (WS-Discovery) active: {0}:{1} -> {2} ({3})",
                                              MulticastIp, WsdPort, _endpoints(0).XAddr, _endpoints(0).EndpointUuid))
                Else
                    Logger.Info(String.Format("WSD (WS-Discovery) active: advertising {0} printers on {1}:{2}",
                                              _endpoints.Count, MulticastIp, WsdPort))
                End If
            Catch ex As Exception
                Logger.Warn("Could not start WSD responder (UDP port 3702 may be busy or blocked): " & ex.Message)
            End Try

        End Sub

        Public Sub [Stop]()

            If Not _running Then Return

            _running = False

            Try

                If _announceTimer IsNot Nothing Then
                    _announceTimer.Dispose()
                    _announceTimer = Nothing
                End If

                SendBye()

            Catch
            End Try

            Try
                If _udp IsNot Nothing Then
                    _udp.DropMulticastGroup(MulticastIp)
                    _udp.Close()
                    _udp = Nothing
                End If
            Catch
            End Try

        End Sub

        Private Sub SendStartupHelloBurst()

            Dim delays() As Integer = New Integer() {0, 2000}

            For Each delayMs As Integer In delays
                If Not _running Then Return
                If delayMs > 0 Then
                    Thread.Sleep(delayMs)
                End If
                If Not _running Then Return
                SendHello()
            Next

        End Sub

        Private Sub OnAnnounceTimer(state As Object)

            If _running Then
                SendHello()
            End If

        End Sub

        Private Sub ListenLoop()

            Dim remoteEp As New IPEndPoint(IPAddress.Any, 0)

            While _running AndAlso _udp IsNot Nothing
                Try

                    Dim data() As Byte = _udp.Receive(remoteEp)

                    If data Is Nothing OrElse data.Length < 40 Then
                        Continue While
                    End If

                    Dim xmlText As String = Encoding.UTF8.GetString(data)

                    If xmlText.IndexOf("Probe", StringComparison.OrdinalIgnoreCase) < 0 AndAlso
                       xmlText.IndexOf("Resolve", StringComparison.OrdinalIgnoreCase) < 0 Then
                        Continue While
                    End If

                    Dim doc As New XmlDocument()

                    doc.XmlResolver = Nothing
                    doc.LoadXml(xmlText)

                    Dim action As String = FindLocalElementText(doc, "Action")
                    Dim msgId As String = FindLocalElementText(doc, "MessageID")

                    If String.IsNullOrEmpty(msgId) Then
                        Continue While
                    End If

                    If action.EndsWith("/Probe", StringComparison.OrdinalIgnoreCase) OrElse
                       HasLocalElement(doc, "Probe") Then

                        Dim typesText As String = FindLocalElementText(doc, "Types")

                        If IsMatchingProbeType(typesText) Then
                            If (DateTime.UtcNow - _lastProbeLogUtc).TotalSeconds > 5 Then
                                _lastProbeLogUtc = DateTime.UtcNow
                                Logger.Info(String.Format("WSD Probe from {0}:{1} (types='{2}') -> sending ProbeMatch",
                                                          remoteEp.Address, remoteEp.Port, typesText.Trim()))
                            End If

                            SendProbeMatch(remoteEp, msgId)
                            ' Also broadcast a rate-limited multicast Hello so Explorer -> Network re-adds the printer if unicast is dropped.
                            If (DateTime.UtcNow - _lastProbeHelloUtc).TotalSeconds > 3 Then
                                _lastProbeHelloUtc = DateTime.UtcNow
                                SendHello()
                            End If

                        End If

                    ElseIf action.EndsWith("/Resolve", StringComparison.OrdinalIgnoreCase) OrElse
                           HasLocalElement(doc, "Resolve") Then

                        Dim addr As String = FindResolveAddress(doc)

                        For Each ep As WsdPrinterEndpoint In _endpoints
                            If String.Equals(addr, ep.EndpointUuid, StringComparison.OrdinalIgnoreCase) Then
                                Logger.Info(String.Format("WSD Resolve from {0}:{1} for '{2}' -> sending ResolveMatch ({3})",
                                                          remoteEp.Address, remoteEp.Port, addr, ep.XAddr))
                                SendResolveMatch(remoteEp, msgId, ep)
                                Exit For
                            End If
                        Next

                    End If
                Catch ex As SocketException
                    If _running Then
                        Logger.Debug("WSD receive socket exception: " & ex.Message)
                    End If
                Catch ex As ObjectDisposedException
                    Exit While
                Catch ex As XmlException
                    ' Ignore non-XML or truncated UDP datagrams
                Catch ex As Exception
                    If _running Then
                        Logger.Debug("WSD listen error: " & ex.Message)
                    End If
                End Try

            End While

        End Sub

        Private Shared Function IsMatchingProbeType(typesText As String) As Boolean

            If String.IsNullOrWhiteSpace(typesText) Then
                Return True
            End If

            Dim lower As String = typesText.ToLowerInvariant()

            Return lower.Contains("printdevicetype") OrElse
                   lower.Contains("printservice") OrElse
                   lower.Contains("wsdp:device") OrElse
                   lower.Contains(":device") OrElse
                   lower.Trim() = "device" OrElse
                   lower.Contains(" device") OrElse
                   lower.Contains("device ")

        End Function

        Private Shared Function HasLocalElement(doc As XmlDocument, localName As String) As Boolean

            Dim nodes As XmlNodeList = doc.GetElementsByTagName("*")

            For Each n As XmlNode In nodes
                If String.Equals(n.LocalName, localName, StringComparison.OrdinalIgnoreCase) Then
                    Return True
                End If
            Next

            Return False

        End Function

        Private Shared Function FindLocalElementText(doc As XmlDocument, localName As String) As String

            Dim nodes As XmlNodeList = doc.GetElementsByTagName("*")

            For Each n As XmlNode In nodes
                If String.Equals(n.LocalName, localName, StringComparison.OrdinalIgnoreCase) Then
                    Return If(n.InnerText, String.Empty).Trim()
                End If
            Next

            Return String.Empty

        End Function

        Private Shared Function FindResolveAddress(doc As XmlDocument) As String

            Dim nodes As XmlNodeList = doc.GetElementsByTagName("*")
            Dim inResolve As Boolean = False

            For Each n As XmlNode In nodes
                If String.Equals(n.LocalName, "Resolve", StringComparison.OrdinalIgnoreCase) Then
                    inResolve = True
                ElseIf inResolve AndAlso String.Equals(n.LocalName, "Address", StringComparison.OrdinalIgnoreCase) Then
                    Return If(n.InnerText, String.Empty).Trim()
                End If
            Next

            Return String.Empty

        End Function

        Private Function NextMsgNum() As Integer
            Return Interlocked.Increment(_messageNumber)
        End Function

        Private Sub SendHello()

            Dim target As New IPEndPoint(MulticastIp, WsdPort)

            For i As Integer = 0 To _endpoints.Count - 1
                If _udp Is Nothing Then Exit For
                If i > 0 Then Thread.Sleep(25)
                Dim xml As String = BuildHelloXml(_endpoints(i))
                SendBytes(Encoding.UTF8.GetBytes(xml), target)
            Next

        End Sub

        Private Sub SendBye()

            Dim target As New IPEndPoint(MulticastIp, WsdPort)

            For i As Integer = 0 To _endpoints.Count - 1
                If _udp Is Nothing Then Exit For
                If i > 0 Then Thread.Sleep(25)
                Dim xml As String = BuildByeXml(_endpoints(i))
                SendBytes(Encoding.UTF8.GetBytes(xml), target)
            Next

        End Sub

        Private Sub SendProbeMatch(target As IPEndPoint, relatesTo As String)

            For i As Integer = 0 To _endpoints.Count - 1
                If _udp Is Nothing Then Exit For
                If i > 0 Then Thread.Sleep(25)
                Dim xml As String = BuildProbeMatchXml(relatesTo, _endpoints(i))
                SendBytes(Encoding.UTF8.GetBytes(xml), target)
            Next

        End Sub

        Private Sub SendResolveMatch(target As IPEndPoint, relatesTo As String, ep As WsdPrinterEndpoint)

            Dim xml As String = BuildResolveMatchXml(relatesTo, ep)

            SendBytes(Encoding.UTF8.GetBytes(xml), target)

        End Sub

        Private Sub SendBytes(payload As Byte(), target As IPEndPoint)
            Try
                If _udp Is Nothing Then Return
                _udp.Send(payload, payload.Length, target)
            Catch ex As Exception
                Logger.Debug("WSD send error: " & ex.Message)
            End Try
        End Sub

        Private Function BuildHelloXml(ep As WsdPrinterEndpoint) As String

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim sb As New StringBuilder()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.Append("<soap:Envelope xmlns:soap=""http://www.w3.org/2003/05/soap-envelope"" ")
            sb.Append("xmlns:wsa=""http://schemas.xmlsoap.org/ws/2004/08/addressing"" ")
            sb.Append("xmlns:wsd=""http://schemas.xmlsoap.org/ws/2005/04/discovery"" ")
            sb.Append("xmlns:wsdp=""http://schemas.xmlsoap.org/ws/2006/02/devprof"" ")
            sb.Append("xmlns:wprt=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">")
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</wsa:To>")
            sb.Append("<wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Hello</wsa:Action>")
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))
            sb.AppendFormat("<wsd:AppSequence InstanceId=""{0}"" MessageNumber=""{1}""/>", _instanceId, NextMsgNum())
            sb.Append("</soap:Header>")
            sb.Append("<soap:Body><wsd:Hello>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(ep.EndpointUuid))
            sb.Append("<wsd:Types>wsdp:Device wprt:PrintDeviceType</wsd:Types>")
            sb.AppendFormat("<wsd:XAddrs>{0}</wsd:XAddrs>", XmlEsc(ep.XAddr))
            sb.Append("<wsd:MetadataVersion>4</wsd:MetadataVersion>")
            sb.Append("</wsd:Hello></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Function BuildByeXml(ep As WsdPrinterEndpoint) As String

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim sb As New StringBuilder()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.Append("<soap:Envelope xmlns:soap=""http://www.w3.org/2003/05/soap-envelope"" ")
            sb.Append("xmlns:wsa=""http://schemas.xmlsoap.org/ws/2004/08/addressing"" ")
            sb.Append("xmlns:wsd=""http://schemas.xmlsoap.org/ws/2005/04/discovery"">")
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</wsa:To>")
            sb.Append("<wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Bye</wsa:Action>")
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))
            sb.AppendFormat("<wsd:AppSequence InstanceId=""{0}"" MessageNumber=""{1}""/>", _instanceId, NextMsgNum())
            sb.Append("</soap:Header>")
            sb.Append("<soap:Body><wsd:Bye>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(ep.EndpointUuid))
            sb.Append("</wsd:Bye></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Function BuildProbeMatchXml(relatesTo As String, ep As WsdPrinterEndpoint) As String

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim sb As New StringBuilder()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.Append("<soap:Envelope xmlns:soap=""http://www.w3.org/2003/05/soap-envelope"" ")
            sb.Append("xmlns:wsa=""http://schemas.xmlsoap.org/ws/2004/08/addressing"" ")
            sb.Append("xmlns:wsd=""http://schemas.xmlsoap.org/ws/2005/04/discovery"" ")
            sb.Append("xmlns:wsdp=""http://schemas.xmlsoap.org/ws/2006/02/devprof"" ")
            sb.Append("xmlns:wprt=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">")
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>")
            sb.Append("<wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/ProbeMatches</wsa:Action>")
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))
            sb.AppendFormat("<wsa:RelatesTo>{0}</wsa:RelatesTo>", XmlEsc(relatesTo))
            sb.AppendFormat("<wsd:AppSequence InstanceId=""{0}"" MessageNumber=""{1}""/>", _instanceId, NextMsgNum())
            sb.Append("</soap:Header>")
            sb.Append("<soap:Body><wsd:ProbeMatches><wsd:ProbeMatch>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(ep.EndpointUuid))
            sb.Append("<wsd:Types>wsdp:Device wprt:PrintDeviceType</wsd:Types>")
            sb.AppendFormat("<wsd:XAddrs>{0}</wsd:XAddrs>", XmlEsc(ep.XAddr))
            sb.Append("<wsd:MetadataVersion>4</wsd:MetadataVersion>")
            sb.Append("</wsd:ProbeMatch></wsd:ProbeMatches></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

        Private Function BuildResolveMatchXml(relatesTo As String, ep As WsdPrinterEndpoint) As String

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim sb As New StringBuilder()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.Append("<soap:Envelope xmlns:soap=""http://www.w3.org/2003/05/soap-envelope"" ")
            sb.Append("xmlns:wsa=""http://schemas.xmlsoap.org/ws/2004/08/addressing"" ")
            sb.Append("xmlns:wsd=""http://schemas.xmlsoap.org/ws/2005/04/discovery"" ")
            sb.Append("xmlns:wsdp=""http://schemas.xmlsoap.org/ws/2006/02/devprof"" ")
            sb.Append("xmlns:wprt=""http://schemas.microsoft.com/windows/2006/08/wdp/print"">")
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>")
            sb.Append("<wsa:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/ResolveMatches</wsa:Action>")
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))
            sb.AppendFormat("<wsa:RelatesTo>{0}</wsa:RelatesTo>", XmlEsc(relatesTo))
            sb.AppendFormat("<wsd:AppSequence InstanceId=""{0}"" MessageNumber=""{1}""/>", _instanceId, NextMsgNum())
            sb.Append("</soap:Header>")
            sb.Append("<soap:Body><wsd:ResolveMatches><wsd:ResolveMatch>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(ep.EndpointUuid))
            sb.Append("<wsd:Types>wsdp:Device wprt:PrintDeviceType</wsd:Types>")
            sb.AppendFormat("<wsd:XAddrs>{0}</wsd:XAddrs>", XmlEsc(ep.XAddr))
            sb.Append("<wsd:MetadataVersion>4</wsd:MetadataVersion>")
            sb.Append("</wsd:ResolveMatch></wsd:ResolveMatches></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function


        Private Shared Function ResolveWsdHost(settings As ServerSettings, fallbackIp As String) As String

            Dim rawHost As String = If(settings IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(settings.Hostname),
                                       settings.Hostname,
                                       Environment.MachineName)
            Dim cleanHost As String = rawHost.Trim().ToLowerInvariant()

            If cleanHost.Length = 0 Then Return fallbackIp
            If cleanHost.EndsWith(".local") Then Return cleanHost
            Return cleanHost & ".local"

        End Function

        Private Shared Function SanitizePnpToken(raw As String, fallback As String) As String

            Dim src As String = If(raw, String.Empty).Trim()
            Dim sb As New StringBuilder()

            For i As Integer = 0 To src.Length - 1
                Dim ch As Char = src(i)
                If Char.IsLetterOrDigit(ch) Then
                    sb.Append(ch)
                ElseIf ch = " "c OrElse ch = "_"c OrElse ch = "-"c Then
                    If sb.Length > 0 AndAlso sb(sb.Length - 1) <> "_"c Then
                        sb.Append("_"c)
                    End If
                End If
            Next

            Dim cleaned As String = sb.ToString().Trim("_"c)
            If cleaned.Length = 0 Then Return fallback
            If cleaned.Length > 48 Then cleaned = cleaned.Substring(0, 48).TrimEnd("_"c)
            Return "Generic_" & cleaned

        End Function

        Private Shared Function XmlEsc(value As String) As String
            If String.IsNullOrEmpty(value) Then Return String.Empty
            Return SecurityElement.Escape(value)
        End Function

        ''' <summary>
        ''' Builds the SOAP WS-Transfer GetResponse metadata document returned at POST /wsd/device.
        ''' </summary>
        Public Shared Function BuildDeviceMetadataXml(settings As ServerSettings, advertisedIp As String, requestBody As Byte()) As String
            Return BuildDeviceMetadataXml(settings, Nothing, advertisedIp, requestBody)
        End Function

        Public Shared Function BuildDeviceMetadataXml(settings As ServerSettings, printer As SharedPrinterEntry, advertisedIp As String, requestBody As Byte()) As String

            Dim relatesTo As String = String.Empty

            If requestBody IsNot Nothing AndAlso requestBody.Length > 0 Then
                Try

                    Dim doc As New XmlDocument()

                    doc.XmlResolver = Nothing
                    doc.LoadXml(Encoding.UTF8.GetString(requestBody))
                    relatesTo = FindLocalElementText(doc, "MessageID")

                Catch
                End Try
            End If

            Dim devPath As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.WsdDevicePath), printer.WsdDevicePath, "/wsd/device")
            Dim prtPath As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.WsdPrintPath), printer.WsdPrintPath, "/wsd/print")
            Dim printerUuid As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.Uuid), printer.Uuid, settings.Uuid)
            Dim dispName As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.DisplayName), printer.DisplayName, settings.DisplayName)
            Dim svcName As String = If(printer IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(printer.ServiceName), printer.ServiceName, settings.ServiceName)

            Dim msgId As String = "urn:uuid:" & Guid.NewGuid().ToString()
            Dim wsdHost As String = ResolveWsdHost(settings, advertisedIp)
            Dim deviceAddr As String = String.Format("http://{0}:{1}{2}", wsdHost, settings.Port, devPath)
            Dim printAddr As String = String.Format("http://{0}:{1}{2}", wsdHost, settings.Port, prtPath)
            Dim friendly As String = If(String.IsNullOrWhiteSpace(dispName), svcName, dispName)
            Dim model As String = If(String.IsNullOrWhiteSpace(settings.MakeAndModel), friendly, settings.MakeAndModel)

            Dim sb As New StringBuilder()

            sb.Append("<?xml version=""1.0"" encoding=""utf-8""?>")
            sb.Append("<soap:Envelope xmlns:soap=""http://www.w3.org/2003/05/soap-envelope"" ")
            sb.Append("xmlns:wsa=""http://schemas.xmlsoap.org/ws/2004/08/addressing"" ")
            sb.Append("xmlns:wsx=""http://schemas.xmlsoap.org/ws/2004/09/mex"" ")
            sb.Append("xmlns:wsdp=""http://schemas.xmlsoap.org/ws/2006/02/devprof"" ")
            sb.Append("xmlns:wprt=""http://schemas.microsoft.com/windows/2006/08/wdp/print"" ")
            sb.Append("xmlns:pnpx=""http://schemas.microsoft.com/windows/pnpx/2005/10"">")
            sb.Append("<soap:Header>")
            sb.Append("<wsa:To>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</wsa:To>")
            sb.Append("<wsa:Action>http://schemas.xmlsoap.org/ws/2004/09/transfer/GetResponse</wsa:Action>")
            sb.AppendFormat("<wsa:MessageID>{0}</wsa:MessageID>", XmlEsc(msgId))

            If relatesTo.Length > 0 Then
                sb.AppendFormat("<wsa:RelatesTo>{0}</wsa:RelatesTo>", XmlEsc(relatesTo))
            End If

            sb.Append("</soap:Header>")
            sb.Append("<soap:Body><wsx:Metadata>")

            sb.Append("<wsx:MetadataSection Dialect=""http://schemas.xmlsoap.org/ws/2006/02/devprof/ThisModel"">")
            sb.Append("<wsdp:ThisModel>")
            sb.Append("<wsdp:Manufacturer>Generic</wsdp:Manufacturer>")
            sb.AppendFormat("<wsdp:ModelName>{0}</wsdp:ModelName>", XmlEsc(model))
            sb.AppendFormat("<wsdp:ModelNumber>{0}</wsdp:ModelNumber>", XmlEsc(My.Application.Info.Version.ToString))
            sb.AppendFormat("<wsdp:PresentationUrl>{0}</wsdp:PresentationUrl>", XmlEsc(String.Format("http://{0}:{1}/", wsdHost, settings.Port)))
            sb.Append("<pnpx:DeviceCategory>Printers</pnpx:DeviceCategory>")
            sb.Append("</wsdp:ThisModel></wsx:MetadataSection>")

            sb.Append("<wsx:MetadataSection Dialect=""http://schemas.xmlsoap.org/ws/2006/02/devprof/ThisDevice"">")
            sb.Append("<wsdp:ThisDevice>")
            sb.AppendFormat("<wsdp:FriendlyName>{0}</wsdp:FriendlyName>", XmlEsc(friendly))
            sb.Append("<wsdp:FirmwareVersion>" & XmlEsc(My.Application.Info.Version.ToString) & "</wsdp:FirmwareVersion>")
            sb.AppendFormat("<wsdp:SerialNumber>{0}</wsdp:SerialNumber>", XmlEsc(printerUuid))
            sb.Append("</wsdp:ThisDevice></wsx:MetadataSection>")

            sb.Append("<wsx:MetadataSection Dialect=""http://schemas.xmlsoap.org/ws/2006/02/devprof/Relationship"">")
            sb.Append("<wsdp:Relationship Type=""http://schemas.xmlsoap.org/ws/2006/02/devprof/host"">")
            sb.Append("<wsdp:Host>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>urn:uuid:{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(printerUuid))
            sb.Append("<wsdp:Types>wsdp:Device wprt:PrintDeviceType</wsdp:Types>")
            sb.Append("<wsdp:ServiceId>urn:uuid:" & XmlEsc(printerUuid) & "</wsdp:ServiceId>")
            sb.Append("</wsdp:Host>")
            sb.Append("<wsdp:Hosted>")
            sb.AppendFormat("<wsa:EndpointReference><wsa:Address>{0}</wsa:Address></wsa:EndpointReference>", XmlEsc(printAddr))
            sb.Append("<wsdp:Types>wprt:PrinterServiceType</wsdp:Types>")
            sb.AppendFormat("<wsdp:ServiceId>{0}</wsdp:ServiceId>", XmlEsc(printAddr))
            Dim pnpHwId As String = SanitizePnpToken(model, "Generic_PostScript_Printer")
            sb.AppendFormat("<pnpx:HardwareId>{0}</pnpx:HardwareId>", XmlEsc(pnpHwId))
            sb.Append("<pnpx:CompatibleId>http://schemas.microsoft.com/windows/2006/08/wdp/print/PrinterServiceType 1284_CID_MS_PS</pnpx:CompatibleId>")
            sb.Append("</wsdp:Hosted>")
            sb.Append("</wsdp:Relationship></wsx:MetadataSection>")

            sb.Append("</wsx:Metadata></soap:Body></soap:Envelope>")

            Return sb.ToString()

        End Function

    End Class

End Namespace
