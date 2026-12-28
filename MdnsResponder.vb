Imports System.IO
Imports System.Net
Imports System.Net.NetworkInformation
Imports System.Net.Sockets
Imports System.Threading

Namespace IppServer

    Public Class MdnsResponder

        Private Shared ReadOnly MulticastIpV4 As IPAddress = IPAddress.Parse("224.0.0.251")
        Private Shared ReadOnly MulticastIpV6 As IPAddress = IPAddress.Parse("ff02::fb")
        Private Const MdnsPort As Integer = 5353

        Private Const TypeA As UShort = 1US
        Private Const TypePtr As UShort = 12US
        Private Const TypeTxt As UShort = 16US
        Private Const TypeAaaa As UShort = 28US
        Private Const TypeSrv As UShort = 33US
        Private Const TypeAny As UShort = 255US
        Private Const ClassIn As UShort = 1US
        Private Const ClassInFlush As UShort = &H8001US

        Private ReadOnly _settings As ServerSettings
        Private ReadOnly _ipAddress As IPAddress
        Private _udpV4 As UdpClient
        Private _udpV6 As UdpClient
        Private ReadOnly _sendSocketsV4 As New List(Of InterfaceSocket)()
        Private ReadOnly _sendSocketsV6 As New List(Of InterfaceSocket)()
        Private ReadOnly _sendLock As New Object()

        Private _running As Boolean = False
        Private _listenThreadV4 As Thread
        Private _listenThreadV6 As Thread
        Private _announceTimer As Timer

        Private Class InterfaceSocket
            Public Property AdapterName As String
            Public Property Family As AddressFamily
            Public Property LocalAddress As IPAddress
            Public Property InterfaceIndex As Integer
            Public Property Client As UdpClient
        End Class

        Private Class MdnsPrinterItem
            Public Property Printer As SharedPrinterEntry
            Public Property InstanceName As String
        End Class

        Private Class DnsQuestion
            Public Property Name As String
            Public Property QType As UShort
        End Class

        Private Class DnsRecordSpec
            Public Property Key As String
            Public Property Owner As String
            Public Property RType As UShort
            Public Property RClass As UShort
            Public Property TargetName As String
            Public Property Port As UShort
            Public Property TxtEntries As List(Of String)
            Public Property Address As IPAddress
        End Class

        Private ReadOnly _serviceType As String = "_ipp._tcp.local"
        Private ReadOnly _universalSubType As String = "_universal._sub._ipp._tcp.local"
        Private ReadOnly _servicesEnumName As String = "_services._dns-sd._udp.local"
        Private ReadOnly _items As New List(Of MdnsPrinterItem)()
        Private ReadOnly _instanceNames As New List(Of String)()
        Private ReadOnly _hostFqdn As String
        Private _primaryIpv6 As IPAddress
        Private _lastQueryLogUtc As DateTime = DateTime.MinValue

        Public Sub New(settings As ServerSettings, advertiseIp As IPAddress)
            Me.New(settings, advertiseIp, Nothing)
        End Sub

        Public Sub New(settings As ServerSettings, advertiseIp As IPAddress, printers As List(Of SharedPrinterEntry))

            _settings = settings
            _ipAddress = advertiseIp

            Dim cleanHost As String = If(settings.Hostname, Environment.MachineName).Trim().ToLowerInvariant()

            If cleanHost.EndsWith(".local") Then
                _hostFqdn = cleanHost
            Else
                _hostFqdn = cleanHost & ".local"
            End If

            Dim effectiveList As New List(Of SharedPrinterEntry)()

            If printers IsNot Nothing AndAlso printers.Count > 0 Then
                effectiveList.AddRange(printers)
            Else
                Dim fallback As New SharedPrinterEntry()
                fallback.TargetPrinterName = settings.TargetPrinterName
                fallback.ResourcePath = settings.ResourcePath
                fallback.DisplayName = settings.DisplayName
                fallback.ServiceName = settings.ServiceName
                fallback.Uuid = settings.Uuid
                fallback.ColorSupported = settings.ColorSupported
                effectiveList.Add(fallback)
            End If

            Dim usedLabels As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            For Each p As SharedPrinterEntry In effectiveList

                Dim baseLabel As String = SanitizeInstanceLabel(p.ServiceName)
                Dim label As String = baseLabel
                Dim suffix As Integer = 2

                While Not usedLabels.Add(label)
                    Dim tag As String = " " & suffix.ToString()
                    label = SanitizeInstanceLabel(baseLabel, 63 - Encoding.UTF8.GetByteCount(tag)) & tag
                    suffix += 1
                End While

                Dim fullInstance As String = label & "." & _serviceType
                Dim item As New MdnsPrinterItem()
                item.Printer = p
                item.InstanceName = fullInstance

                _items.Add(item)
                _instanceNames.Add(fullInstance)

            Next

        End Sub

        Private Shared Function SanitizeInstanceLabel(rawName As String, Optional maxBytes As Integer = 63) As String

            Dim cleanInstance As String = If(rawName, "IPP Printer on " & Environment.MachineName).Replace(".", " ").Trim()

            While cleanInstance.Contains("  ")
                cleanInstance = cleanInstance.Replace("  ", " ")
            End While

            If cleanInstance.Length = 0 Then cleanInstance = "IPP Printer on " & Environment.MachineName

            ' Enforce RFC 1035 single DNS label limit (63 UTF-8 bytes) without breaking characters
            While Encoding.UTF8.GetByteCount(cleanInstance) > maxBytes AndAlso cleanInstance.Length > 1
                cleanInstance = cleanInstance.Substring(0, cleanInstance.Length - 1).TrimEnd()
            End While

            Return cleanInstance

        End Function

        Public Sub Start()

            If Not _settings.EnableMdns Then
                Logger.Info("mDNS discovery is disabled in INI configuration.")
                Return
            End If

            If _running Then Return

            Dim v4Started As Boolean = StartIpv4Sockets()
            Dim v6Started As Boolean = StartIpv6Sockets()

            If Not v4Started AndAlso Not v6Started Then
                Logger.Warn("Could not start mDNS responder on IPv4 or IPv6 (port 5353 may be busy or blocked).")
                Return
            End If

            _running = True

            If v4Started Then
                _listenThreadV4 = New Thread(AddressOf ListenLoopV4)
                _listenThreadV4.IsBackground = True
                _listenThreadV4.Name = "MdnsListenLoopV4"
                _listenThreadV4.Start()
            End If

            If v6Started Then
                _listenThreadV6 = New Thread(AddressOf ListenLoopV6)
                _listenThreadV6.IsBackground = True
                _listenThreadV6.Name = "MdnsListenLoopV6"
                _listenThreadV6.Start()
            End If

            ' Send initial burst of 3 announcements (RFC 6762 §8.3: 0s, 1s, 3s) without blocking Start().
            Dim ttl As UInteger = CUInt(_settings.TtlSeconds)
            ThreadPool.QueueUserWorkItem(Sub(state As Object)
                                             SendStartupBurst(ttl)
                                         End Sub)

            Dim periodicMs As Integer = Math.Max(15000, (_settings.TtlSeconds \ 3) * 1000)
            _announceTimer = New Timer(AddressOf OnAnnounceTimer, Nothing, periodicMs, periodicMs)

            Dim stackInfo As String
            If v4Started AndAlso v6Started Then
                stackInfo = String.Format("dual-stack {0}/{1}:{2} ({3} v4 / {4} v6 ifaces)",
                                          MulticastIpV4, MulticastIpV6, MdnsPort, _sendSocketsV4.Count, _sendSocketsV6.Count)
            ElseIf v4Started Then
                stackInfo = String.Format("IPv4 {0}:{1} ({2} ifaces)",
                                          MulticastIpV4, MdnsPort, _sendSocketsV4.Count)
            Else
                stackInfo = String.Format("IPv6 {0}:{1} ({2} ifaces)",
                                          MulticastIpV6, MdnsPort, _sendSocketsV6.Count)
            End If

            If _items.Count = 1 Then
                Logger.Info(String.Format("mDNS/DNS-SD active: broadcasting '{0}' on {1} -> {2} ({3}:{4})",
                                          _items(0).InstanceName, stackInfo, _hostFqdn, _ipAddress, _settings.Port))
            Else
                Logger.Info(String.Format("mDNS/DNS-SD active: broadcasting {0} printers on {1} -> {2} ({3}:{4})",
                                          _items.Count, stackInfo, _hostFqdn, _ipAddress, _settings.Port))
            End If

        End Sub

        Private Function StartIpv4Sockets() As Boolean

            Try
                _udpV4 = New UdpClient(AddressFamily.InterNetwork)
                _udpV4.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, True)
                _udpV4.ExclusiveAddressUse = False
                _udpV4.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, True)
                _udpV4.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255)
                _udpV4.Client.Bind(New IPEndPoint(IPAddress.Any, MdnsPort))

                Try
                    Dim ipBytes() As Byte = _ipAddress.GetAddressBytes()
                    _udpV4.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ipBytes)
                Catch
                End Try

                Dim joinedAny As Boolean = False

                Try
                    For Each ni As NetworkInterface In NetworkInterface.GetAllNetworkInterfaces()
                        If ni.OperationalStatus <> OperationalStatus.Up Then Continue For
                        If ni.NetworkInterfaceType = NetworkInterfaceType.Loopback OrElse ni.NetworkInterfaceType = NetworkInterfaceType.Tunnel Then Continue For
                        Dim ipProps As IPInterfaceProperties = ni.GetIPProperties()
                        Dim v4Props As IPv4InterfaceProperties = Nothing
                        Dim ifIndex As Integer = 0

                        Try
                            v4Props = ipProps.GetIPv4Properties()
                            If v4Props IsNot Nothing Then ifIndex = v4Props.Index
                        Catch
                        End Try

                        For Each uni As UnicastIPAddressInformation In ipProps.UnicastAddresses
                            If uni.Address.AddressFamily = AddressFamily.InterNetwork AndAlso Not IPAddress.IsLoopback(uni.Address) Then
                                Try
                                    _udpV4.JoinMulticastGroup(MulticastIpV4, uni.Address)
                                    joinedAny = True
                                    Logger.Debug("mDNS IPv4 joined multicast group on " & ni.Name & " (" & uni.Address.ToString() & ")")
                                Catch
                                End Try

                                TryAddSendSocketV4(ni.Name, uni.Address, ifIndex)
                            End If
                        Next
                    Next
                Catch
                End Try

                If Not joinedAny Then
                    _udpV4.JoinMulticastGroup(MulticastIpV4, _ipAddress)
                    TryAddSendSocketV4("primary", _ipAddress, 0)
                End If

                Return True
            Catch ex As Exception
                Logger.Warn("Could not start IPv4 mDNS listener: " & ex.Message)
                Try
                    If _udpV4 IsNot Nothing Then
                        _udpV4.Close()
                        _udpV4 = Nothing
                    End If
                Catch
                End Try
                Return False
            End Try

        End Function

        Private Sub TryAddSendSocketV4(adapterName As String, localAddr As IPAddress, ifIndex As Integer)

            If localAddr Is Nothing OrElse localAddr.AddressFamily <> AddressFamily.InterNetwork Then Return
            If IPAddress.IsLoopback(localAddr) Then Return

            Dim client As UdpClient = Nothing

            Try
                client = New UdpClient(AddressFamily.InterNetwork)
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, True)
                client.ExclusiveAddressUse = False
                client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, True)
                client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255)
                client.Client.Bind(New IPEndPoint(localAddr, MdnsPort))
                client.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, localAddr.GetAddressBytes())

                Dim entry As New InterfaceSocket()
                entry.AdapterName = adapterName
                entry.Family = AddressFamily.InterNetwork
                entry.LocalAddress = localAddr
                entry.InterfaceIndex = ifIndex
                entry.Client = client

                SyncLock _sendLock
                    _sendSocketsV4.Add(entry)
                End SyncLock

                Logger.Debug("mDNS IPv4 outbound socket ready on " & adapterName & " (" & localAddr.ToString() & ")")
            Catch ex As Exception
                Logger.Debug("mDNS IPv4 outbound socket skipped for " & adapterName & " (" & localAddr.ToString() & "): " & ex.Message)
                Try
                    If client IsNot Nothing Then client.Close()
                Catch
                End Try
            End Try

        End Sub

        Private Function StartIpv6Sockets() As Boolean

            If Not Socket.OSSupportsIPv6 Then
                Logger.Debug("IPv6 is not supported by the OS; skipping mDNS IPv6 socket.")
                Return False
            End If

            Try
                _udpV6 = New UdpClient(AddressFamily.InterNetworkV6)
                _udpV6.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, True)
                _udpV6.ExclusiveAddressUse = False
                _udpV6.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastLoopback, True)
                _udpV6.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 255)
                _udpV6.Client.Bind(New IPEndPoint(IPAddress.IPv6Any, MdnsPort))

                Dim joinedAny As Boolean = False

                Try
                    For Each ni As NetworkInterface In NetworkInterface.GetAllNetworkInterfaces()
                        If ni.OperationalStatus <> OperationalStatus.Up Then Continue For
                        If ni.NetworkInterfaceType = NetworkInterfaceType.Loopback OrElse ni.NetworkInterfaceType = NetworkInterfaceType.Tunnel Then Continue For
                        If Not ni.Supports(NetworkInterfaceComponent.IPv6) Then Continue For

                        Dim ipProps As IPInterfaceProperties = ni.GetIPProperties()
                        Dim v6Props As IPv6InterfaceProperties = Nothing

                        Try
                            v6Props = ipProps.GetIPv6Properties()
                        Catch
                        End Try

                        If v6Props Is Nothing OrElse v6Props.Index <= 0 Then Continue For

                        Dim ifIndex As Integer = v6Props.Index
                        Dim bindAddr As IPAddress = Nothing

                        For Each uni As UnicastIPAddressInformation In ipProps.UnicastAddresses
                            If uni.Address.AddressFamily = AddressFamily.InterNetworkV6 AndAlso Not IPAddress.IsLoopback(uni.Address) Then
                                If bindAddr Is Nothing OrElse uni.Address.IsIPv6LinkLocal Then
                                    bindAddr = uni.Address
                                End If
                                If _primaryIpv6 Is Nothing AndAlso Not uni.Address.IsIPv6Teredo Then
                                    _primaryIpv6 = uni.Address
                                End If
                            End If
                        Next

                        If bindAddr Is Nothing Then Continue For

                        Try
                            _udpV6.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership,
                                                          New IPv6MulticastOption(MulticastIpV6, CLng(ifIndex)))
                            joinedAny = True
                            Logger.Debug("mDNS IPv6 joined ff02::fb on " & ni.Name & " (ifIndex=" & ifIndex.ToString() & ")")
                        Catch exJoin As Exception
                            Logger.Debug("mDNS IPv6 join failed on " & ni.Name & ": " & exJoin.Message)
                        End Try

                        TryAddSendSocketV6(ni.Name, bindAddr, ifIndex)
                    Next
                Catch
                End Try

                If Not joinedAny Then
                    _udpV6.Close()
                    _udpV6 = Nothing
                    Logger.Debug("No active IPv6 interfaces joined ff02::fb; IPv4 mDNS continues normally.")
                    Return False
                End If

                Return True
            Catch ex As Exception
                Logger.Debug("Could not start IPv6 mDNS listener: " & ex.Message)
                Try
                    If _udpV6 IsNot Nothing Then
                        _udpV6.Close()
                        _udpV6 = Nothing
                    End If
                Catch
                End Try
                Return False
            End Try

        End Function

        Private Sub TryAddSendSocketV6(adapterName As String, localAddr As IPAddress, ifIndex As Integer)

            If localAddr Is Nothing OrElse localAddr.AddressFamily <> AddressFamily.InterNetworkV6 Then Return
            If IPAddress.IsLoopback(localAddr) OrElse ifIndex <= 0 Then Return

            Dim client As UdpClient = Nothing

            Try
                Dim bindBytes() As Byte = localAddr.GetAddressBytes()
                Dim scopedAddr As New IPAddress(bindBytes, CLng(ifIndex))

                client = New UdpClient(AddressFamily.InterNetworkV6)
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, True)
                client.ExclusiveAddressUse = False
                client.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastLoopback, True)
                client.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastTimeToLive, 255)
                client.Client.Bind(New IPEndPoint(scopedAddr, MdnsPort))
                client.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, BitConverter.GetBytes(ifIndex))

                Dim entry As New InterfaceSocket()
                entry.AdapterName = adapterName
                entry.Family = AddressFamily.InterNetworkV6
                entry.LocalAddress = scopedAddr
                entry.InterfaceIndex = ifIndex
                entry.Client = client

                SyncLock _sendLock
                    _sendSocketsV6.Add(entry)
                End SyncLock

                Logger.Debug("mDNS IPv6 outbound socket ready on " & adapterName & " (" & scopedAddr.ToString() & ")")
            Catch ex As Exception
                Logger.Debug("mDNS IPv6 outbound socket skipped for " & adapterName & ": " & ex.Message)
                Try
                    If client IsNot Nothing Then client.Close()
                Catch
                End Try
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

                SendMulticastAnnouncement(0UI)
            Catch
            End Try

            SyncLock _sendLock
                For Each s As InterfaceSocket In _sendSocketsV4
                    Try
                        If s.Client IsNot Nothing Then s.Client.Close()
                    Catch
                    End Try
                Next
                _sendSocketsV4.Clear()

                For Each s As InterfaceSocket In _sendSocketsV6
                    Try
                        If s.Client IsNot Nothing Then s.Client.Close()
                    Catch
                    End Try
                Next
                _sendSocketsV6.Clear()
            End SyncLock

            Try
                If _udpV4 IsNot Nothing Then
                    _udpV4.DropMulticastGroup(MulticastIpV4)
                    _udpV4.Close()
                    _udpV4 = Nothing
                End If
            Catch
            End Try

            Try
                If _udpV6 IsNot Nothing Then
                    _udpV6.Close()
                    _udpV6 = Nothing
                End If
            Catch
            End Try

        End Sub

        Public Shared Function DetectLocalIpv4(preferredIp As String) As IPAddress

            If Not String.IsNullOrWhiteSpace(preferredIp) Then

                Dim parsed As IPAddress = Nothing

                If IPAddress.TryParse(preferredIp.Trim(), parsed) AndAlso parsed.AddressFamily = AddressFamily.InterNetwork Then
                    Return parsed
                End If

            End If

            Try
                For Each ni As NetworkInterface In NetworkInterface.GetAllNetworkInterfaces()

                    If ni.OperationalStatus <> OperationalStatus.Up Then Continue For
                    If ni.NetworkInterfaceType = NetworkInterfaceType.Loopback OrElse ni.NetworkInterfaceType = NetworkInterfaceType.Tunnel Then Continue For
                    Dim desc As String = If(ni.Description, String.Empty).ToLowerInvariant()

                    If desc.Contains("virtual") OrElse desc.Contains("hyper-v") OrElse desc.Contains("wsl") OrElse desc.Contains("vmware") Then
                        Continue For
                    End If

                    Dim ipProps As IPInterfaceProperties = ni.GetIPProperties()

                    If ipProps.GatewayAddresses.Count = 0 Then Continue For

                    For Each uni As UnicastIPAddressInformation In ipProps.UnicastAddresses
                        If uni.Address.AddressFamily = AddressFamily.InterNetwork AndAlso Not IPAddress.IsLoopback(uni.Address) Then
                            Return uni.Address
                        End If
                    Next

                Next

                For Each ni As NetworkInterface In NetworkInterface.GetAllNetworkInterfaces()
                    If ni.OperationalStatus <> OperationalStatus.Up Then Continue For
                    If ni.NetworkInterfaceType = NetworkInterfaceType.Loopback OrElse ni.NetworkInterfaceType = NetworkInterfaceType.Tunnel Then Continue For

                    Dim ipProps As IPInterfaceProperties = ni.GetIPProperties()

                    If ipProps.GatewayAddresses.Count = 0 Then Continue For

                    For Each uni As UnicastIPAddressInformation In ipProps.UnicastAddresses
                        If uni.Address.AddressFamily = AddressFamily.InterNetwork AndAlso Not IPAddress.IsLoopback(uni.Address) Then
                            Return uni.Address
                        End If
                    Next

                Next

            Catch
            End Try

            Return IPAddress.Loopback

        End Function

        Private Sub SendStartupBurst(ttl As UInteger)

            Dim delays() As Integer = New Integer() {0, 1000, 2000}

            For Each delayMs As Integer In delays
                If Not _running Then Return
                If delayMs > 0 Then
                    Thread.Sleep(delayMs)
                End If
                If Not _running Then Return
                SendMulticastAnnouncement(ttl)
            Next

        End Sub

        Private Sub OnAnnounceTimer(state As Object)
            If _running Then
                SendMulticastAnnouncement(CUInt(_settings.TtlSeconds))
            End If
        End Sub

        Private Sub ListenLoopV4()

            Dim remoteEp As New IPEndPoint(IPAddress.Any, 0)

            While _running AndAlso _udpV4 IsNot Nothing

                Try
                    Dim data() As Byte = _udpV4.Receive(remoteEp)
                    HandleIncomingPacket(data, remoteEp, AddressFamily.InterNetwork)
                Catch ex As SocketException
                    If _running Then
                        Logger.Debug("mDNS IPv4 receive socket exception: " & ex.Message)
                    End If
                Catch ex As ObjectDisposedException
                    Exit While
                Catch ex As Exception
                    If _running Then
                        Logger.Debug("mDNS IPv4 listen error: " & ex.Message)
                    End If
                End Try

            End While

        End Sub

        Private Sub ListenLoopV6()

            Dim remoteEp As New IPEndPoint(IPAddress.IPv6Any, 0)

            While _running AndAlso _udpV6 IsNot Nothing

                Try
                    Dim data() As Byte = _udpV6.Receive(remoteEp)
                    HandleIncomingPacket(data, remoteEp, AddressFamily.InterNetworkV6)
                Catch ex As SocketException
                    If _running Then
                        Logger.Debug("mDNS IPv6 receive socket exception: " & ex.Message)
                    End If
                Catch ex As ObjectDisposedException
                    Exit While
                Catch ex As Exception
                    If _running Then
                        Logger.Debug("mDNS IPv6 listen error: " & ex.Message)
                    End If
                End Try

            End While

        End Sub

        Private Sub HandleIncomingPacket(data As Byte(), remoteEp As IPEndPoint, receiveFamily As AddressFamily)

            If data Is Nothing OrElse data.Length < 12 Then Return

            Dim txId As UShort = ReadUInt16BE(data, 0)
            Dim flags As UShort = ReadUInt16BE(data, 2)
            Dim isResponse As Boolean = ((flags And &H8000US) <> 0US)

            If isResponse Then Return

            Dim qdCount As UShort = ReadUInt16BE(data, 4)

            If qdCount = 0US Then Return

            Dim offset As Integer = 12
            Dim matchedQuestions As New List(Of DnsQuestion)()
            Dim wantsUnicast As Boolean = (remoteEp.Port <> MdnsPort)

            For i As Integer = 0 To CInt(qdCount) - 1

                Dim qName As String = ReadDnsName(data, offset)

                If offset + 4 > data.Length Then Exit For

                Dim qType As UShort = ReadUInt16BE(data, offset)
                Dim qClassRaw As UShort = ReadUInt16BE(data, offset + 2)

                offset += 4

                If (qClassRaw And &H8000US) <> 0US Then
                    wantsUnicast = True
                End If

                If IsRelevantQueryName(qName) Then
                    Dim dq As New DnsQuestion()
                    dq.Name = qName
                    dq.QType = qType
                    matchedQuestions.Add(dq)
                End If

            Next

            If matchedQuestions.Count = 0 Then Return

            Dim ttl As UInteger = CUInt(_settings.TtlSeconds)

            If (DateTime.UtcNow - _lastQueryLogUtc).TotalSeconds > 5 Then
                _lastQueryLogUtc = DateTime.UtcNow
                Logger.Info(String.Format("mDNS query '{0}' (type={1}, {2} matches) from {3}:{4} (unicast={5})",
                                          matchedQuestions(0).Name, matchedQuestions(0).QType, matchedQuestions.Count,
                                          remoteEp.Address, remoteEp.Port, wantsUnicast))
            End If

            Dim ipv6ForReply As IPAddress = GetBestIpv6ForEndpoint(remoteEp)

            Dim answers As New List(Of DnsRecordSpec)()
            Dim additionals As New List(Of DnsRecordSpec)()
            BuildQueryResponseRecords(matchedQuestions, ipv6ForReply, answers, additionals)

            If answers.Count = 0 AndAlso additionals.Count = 0 Then Return

            ' Per RFC 6762 §5.4 / §6.7, reply unicast when requested (QU bit or legacy ephemeral port).
            If wantsUnicast Then
                Dim unicastPacket() As Byte = BuildDnsPacket(txId, ttl, answers, additionals)
                SendUnicastBytes(unicastPacket, remoteEp, receiveFamily)
            End If

            Dim multicastPacket() As Byte = BuildDnsPacket(0US, ttl, answers, additionals)
            SendMulticastBytes(multicastPacket, receiveFamily)

        End Sub

        Private Function IsRelevantQueryName(qName As String) As Boolean

            If String.IsNullOrEmpty(qName) Then Return False

            If qName.Equals(_serviceType, StringComparison.OrdinalIgnoreCase) OrElse
               qName.Equals(_servicesEnumName, StringComparison.OrdinalIgnoreCase) OrElse
               qName.Equals(_hostFqdn, StringComparison.OrdinalIgnoreCase) Then
                Return True
            End If

            If _settings.AdvertiseUniversalSubType AndAlso qName.Equals(_universalSubType, StringComparison.OrdinalIgnoreCase) Then
                Return True
            End If

            For Each instName As String In _instanceNames
                If qName.Equals(instName, StringComparison.OrdinalIgnoreCase) Then
                    Return True
                End If
            Next

            Return False

        End Function

        Private Function GetBestIpv6ForEndpoint(remoteEp As IPEndPoint) As IPAddress

            If remoteEp IsNot Nothing AndAlso remoteEp.AddressFamily = AddressFamily.InterNetworkV6 Then
                Dim scopeId As Long = remoteEp.Address.ScopeId
                SyncLock _sendLock
                    If scopeId > 0 Then
                        For Each s As InterfaceSocket In _sendSocketsV6
                            If CLng(s.InterfaceIndex) = scopeId AndAlso s.LocalAddress IsNot Nothing Then
                                Return s.LocalAddress
                            End If
                        Next
                    End If
                    If _sendSocketsV6.Count > 0 Then
                        Return _sendSocketsV6(0).LocalAddress
                    End If
                End SyncLock
            End If

            Return _primaryIpv6

        End Function

        Private Sub SendMulticastAnnouncement(ttl As UInteger)

            Try
                For i As Integer = 0 To _items.Count - 1
                    If i > 0 Then Thread.Sleep(25)
                    SendItemAnnouncementOnAllInterfaces(_items(i), ttl)
                Next
            Catch ex As Exception
                Logger.Debug("mDNS multicast announce error: " & ex.Message)
            End Try

        End Sub

        Private Sub SendItemAnnouncementOnAllInterfaces(item As MdnsPrinterItem, ttl As UInteger)

            Dim socketsV4 As New List(Of InterfaceSocket)()
            Dim socketsV6 As New List(Of InterfaceSocket)()

            SyncLock _sendLock
                socketsV4.AddRange(_sendSocketsV4)
                socketsV6.AddRange(_sendSocketsV6)
            End SyncLock

            ' Send on each IPv4 interface socket
            Dim v4Answers As New List(Of DnsRecordSpec)()
            Dim v4Additionals As New List(Of DnsRecordSpec)()
            BuildAnnouncementRecords(item, _primaryIpv6, v4Answers, v4Additionals)
            Dim v4Packet() As Byte = BuildDnsPacket(0US, ttl, v4Answers, v4Additionals)
            Dim v4Target As New IPEndPoint(MulticastIpV4, MdnsPort)

            If socketsV4.Count > 0 Then
                For Each s As InterfaceSocket In socketsV4
                    Try
                        If s.Client IsNot Nothing Then
                            s.Client.Send(v4Packet, v4Packet.Length, v4Target)
                        End If
                    Catch ex As Exception
                        Logger.Debug("mDNS IPv4 announce failed on " & s.AdapterName & ": " & ex.Message)
                    End Try
                Next
            ElseIf _udpV4 IsNot Nothing Then
                Try
                    _udpV4.Send(v4Packet, v4Packet.Length, v4Target)
                Catch
                End Try
            End If

            ' Send on each IPv6 interface socket (using that interface's own IPv6 address in AAAA)
            Dim v6Target As New IPEndPoint(MulticastIpV6, MdnsPort)

            If socketsV6.Count > 0 Then
                For Each s As InterfaceSocket In socketsV6
                    Try
                        If s.Client IsNot Nothing Then
                            Dim v6Answers As New List(Of DnsRecordSpec)()
                            Dim v6Additionals As New List(Of DnsRecordSpec)()
                            BuildAnnouncementRecords(item, s.LocalAddress, v6Answers, v6Additionals)
                            Dim v6Packet() As Byte = BuildDnsPacket(0US, ttl, v6Answers, v6Additionals)
                            s.Client.Send(v6Packet, v6Packet.Length, v6Target)
                        End If
                    Catch ex As Exception
                        Logger.Debug("mDNS IPv6 announce failed on " & s.AdapterName & ": " & ex.Message)
                    End Try
                Next
            End If

        End Sub

        Private Sub SendMulticastBytes(packet As Byte(), preferredFamily As AddressFamily)

            Dim socketsV4 As New List(Of InterfaceSocket)()
            Dim socketsV6 As New List(Of InterfaceSocket)()

            SyncLock _sendLock
                socketsV4.AddRange(_sendSocketsV4)
                socketsV6.AddRange(_sendSocketsV6)
            End SyncLock

            If preferredFamily = AddressFamily.InterNetworkV6 Then
                Dim v6Target As New IPEndPoint(MulticastIpV6, MdnsPort)
                If socketsV6.Count > 0 Then
                    For Each s As InterfaceSocket In socketsV6
                        Try
                            If s.Client IsNot Nothing Then s.Client.Send(packet, packet.Length, v6Target)
                        Catch ex As Exception
                            Logger.Debug("mDNS IPv6 reply failed on " & s.AdapterName & ": " & ex.Message)
                        End Try
                    Next
                ElseIf _udpV6 IsNot Nothing Then
                    Try
                        _udpV6.Send(packet, packet.Length, v6Target)
                    Catch
                    End Try
                End If
            Else
                Dim v4Target As New IPEndPoint(MulticastIpV4, MdnsPort)
                If socketsV4.Count > 0 Then
                    For Each s As InterfaceSocket In socketsV4
                        Try
                            If s.Client IsNot Nothing Then s.Client.Send(packet, packet.Length, v4Target)
                        Catch ex As Exception
                            Logger.Debug("mDNS IPv4 reply failed on " & s.AdapterName & ": " & ex.Message)
                        End Try
                    Next
                ElseIf _udpV4 IsNot Nothing Then
                    Try
                        _udpV4.Send(packet, packet.Length, v4Target)
                    Catch
                    End Try
                End If
            End If

        End Sub

        Private Sub SendUnicastBytes(packet As Byte(), remoteEp As IPEndPoint, receiveFamily As AddressFamily)

            Try
                If receiveFamily = AddressFamily.InterNetworkV6 Then
                    If _udpV6 IsNot Nothing Then
                        _udpV6.Send(packet, packet.Length, remoteEp)
                    End If
                Else
                    If _udpV4 IsNot Nothing Then
                        _udpV4.Send(packet, packet.Length, remoteEp)
                    End If
                End If
            Catch ex As Exception
                Logger.Debug("mDNS unicast response error: " & ex.Message)
            End Try

        End Sub

        Private Sub BuildAnnouncementRecords(item As MdnsPrinterItem,
                                             ipv6Addr As IPAddress,
                                             answers As List(Of DnsRecordSpec),
                                             additionals As List(Of DnsRecordSpec))

            Dim answerKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim addKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            ' RFC 6762 / DNS-SD: PTR records go in Answers; SRV, TXT, A, AAAA go in Additional Records.
            AddRecord(answers, answerKeys, MakePtrRecord(_servicesEnumName, _serviceType))
            AddRecord(answers, answerKeys, MakePtrRecord(_serviceType, item.InstanceName))

            If _settings.AdvertiseUniversalSubType Then
                AddRecord(answers, answerKeys, MakePtrRecord(_universalSubType, item.InstanceName))
            End If

            AddRecord(additionals, addKeys, MakeSrvRecord(item.InstanceName), answerKeys)
            AddRecord(additionals, addKeys, MakeTxtRecord(item.InstanceName, item.Printer), answerKeys)
            AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)

            If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
            End If

        End Sub

        Private Sub BuildQueryResponseRecords(questions As List(Of DnsQuestion),
                                              ipv6Addr As IPAddress,
                                              answers As List(Of DnsRecordSpec),
                                              additionals As List(Of DnsRecordSpec))

            Dim answerKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim addKeys As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            For Each q As DnsQuestion In questions

                If q.Name.Equals(_servicesEnumName, StringComparison.OrdinalIgnoreCase) Then
                    If q.QType = TypePtr OrElse q.QType = TypeAny Then
                        AddRecord(answers, answerKeys, MakePtrRecord(_servicesEnumName, _serviceType))
                    End If

                ElseIf q.Name.Equals(_serviceType, StringComparison.OrdinalIgnoreCase) Then
                    If q.QType = TypePtr OrElse q.QType = TypeAny Then
                        For Each item As MdnsPrinterItem In _items
                            AddRecord(answers, answerKeys, MakePtrRecord(_serviceType, item.InstanceName))
                        Next
                        For Each item As MdnsPrinterItem In _items
                            AddRecord(additionals, addKeys, MakeSrvRecord(item.InstanceName), answerKeys)
                            AddRecord(additionals, addKeys, MakeTxtRecord(item.InstanceName, item.Printer), answerKeys)
                        Next
                        AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)
                        If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                            AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
                        End If
                    End If

                ElseIf _settings.AdvertiseUniversalSubType AndAlso q.Name.Equals(_universalSubType, StringComparison.OrdinalIgnoreCase) Then
                    If q.QType = TypePtr OrElse q.QType = TypeAny Then
                        For Each item As MdnsPrinterItem In _items
                            AddRecord(answers, answerKeys, MakePtrRecord(_universalSubType, item.InstanceName))
                        Next
                        For Each item As MdnsPrinterItem In _items
                            AddRecord(additionals, addKeys, MakeSrvRecord(item.InstanceName), answerKeys)
                            AddRecord(additionals, addKeys, MakeTxtRecord(item.InstanceName, item.Printer), answerKeys)
                        Next
                        AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)
                        If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                            AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
                        End If
                    End If

                ElseIf q.Name.Equals(_hostFqdn, StringComparison.OrdinalIgnoreCase) Then
                    If q.QType = TypeA OrElse q.QType = TypeAny Then
                        AddRecord(answers, answerKeys, MakeARecord(_hostFqdn, _ipAddress))
                    End If
                    If (q.QType = TypeAaaa OrElse q.QType = TypeAny) AndAlso ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                        AddRecord(answers, answerKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr))
                    End If

                Else
                    For Each item As MdnsPrinterItem In _items
                        If q.Name.Equals(item.InstanceName, StringComparison.OrdinalIgnoreCase) Then
                            If q.QType = TypeSrv Then
                                AddRecord(answers, answerKeys, MakeSrvRecord(item.InstanceName))
                                AddRecord(additionals, addKeys, MakeTxtRecord(item.InstanceName, item.Printer), answerKeys)
                                AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)
                                If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                                    AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
                                End If
                            ElseIf q.QType = TypeTxt Then
                                AddRecord(answers, answerKeys, MakeTxtRecord(item.InstanceName, item.Printer))
                                AddRecord(additionals, addKeys, MakeSrvRecord(item.InstanceName), answerKeys)
                                AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)
                                If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                                    AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
                                End If
                            ElseIf q.QType = TypeAny Then
                                AddRecord(answers, answerKeys, MakeSrvRecord(item.InstanceName))
                                AddRecord(answers, answerKeys, MakeTxtRecord(item.InstanceName, item.Printer))
                                AddRecord(additionals, addKeys, MakeARecord(_hostFqdn, _ipAddress), answerKeys)
                                If ipv6Addr IsNot Nothing AndAlso ipv6Addr.AddressFamily = AddressFamily.InterNetworkV6 Then
                                    AddRecord(additionals, addKeys, MakeAaaaRecord(_hostFqdn, ipv6Addr), answerKeys)
                                End If
                            End If
                            Exit For
                        End If
                    Next
                End If

            Next

            ' Ensure no record placed in Answers is duplicated in Additional Records
            If additionals.Count > 0 AndAlso answerKeys.Count > 0 Then
                For i As Integer = additionals.Count - 1 To 0 Step -1
                    If answerKeys.Contains(additionals(i).Key) Then
                        additionals.RemoveAt(i)
                    End If
                Next
            End If

        End Sub

        Private Shared Sub AddRecord(targetList As List(Of DnsRecordSpec),
                                     targetKeys As HashSet(Of String),
                                     rec As DnsRecordSpec,
                                     Optional excludeKeys As HashSet(Of String) = Nothing)

            If rec Is Nothing Then Return
            If excludeKeys IsNot Nothing AndAlso excludeKeys.Contains(rec.Key) Then Return
            If targetKeys.Add(rec.Key) Then
                targetList.Add(rec)
            End If

        End Sub

        Private Function MakePtrRecord(owner As String, target As String) As DnsRecordSpec
            Dim r As New DnsRecordSpec()
            r.Owner = owner
            r.RType = TypePtr
            r.RClass = ClassIn
            r.TargetName = target
            r.Key = "PTR|" & owner & "|" & target
            Return r
        End Function

        Private Function MakeSrvRecord(owner As String) As DnsRecordSpec
            Dim r As New DnsRecordSpec()
            r.Owner = owner
            r.RType = TypeSrv
            r.RClass = ClassInFlush
            r.TargetName = _hostFqdn
            r.Port = CUShort(_settings.Port)
            r.Key = "SRV|" & owner
            Return r
        End Function

        Private Function MakeTxtRecord(owner As String, printer As SharedPrinterEntry) As DnsRecordSpec
            Dim r As New DnsRecordSpec()
            r.Owner = owner
            r.RType = TypeTxt
            r.RClass = ClassInFlush
            r.TxtEntries = BuildTxtEntries(printer)
            r.Key = "TXT|" & owner
            Return r
        End Function

        Private Function MakeARecord(owner As String, ip As IPAddress) As DnsRecordSpec
            Dim r As New DnsRecordSpec()
            r.Owner = owner
            r.RType = TypeA
            r.RClass = ClassInFlush
            r.Address = ip
            r.Key = "A|" & owner & "|" & ip.ToString()
            Return r
        End Function

        Private Function MakeAaaaRecord(owner As String, ip As IPAddress) As DnsRecordSpec
            Dim r As New DnsRecordSpec()
            r.Owner = owner
            r.RType = TypeAaaa
            r.RClass = ClassInFlush
            r.Address = ip
            r.Key = "AAAA|" & owner & "|" & ip.ToString()
            Return r
        End Function

        Private Function BuildDnsPacket(txId As UShort,
                                        ttl As UInteger,
                                        answers As List(Of DnsRecordSpec),
                                        additionals As List(Of DnsRecordSpec)) As Byte()

            Dim ms As New MemoryStream()
            Dim nameOffsets As New Dictionary(Of String, Integer)(StringComparer.OrdinalIgnoreCase)

            ' DNS Header
            WriteUInt16BE(ms, txId)                        ' Transaction ID (0 for multicast, echoed for unicast)
            WriteUInt16BE(ms, &H8400US)                    ' Response, Authoritative
            WriteUInt16BE(ms, 0US)                         ' QDCOUNT
            WriteUInt16BE(ms, CUShort(answers.Count))      ' ANCOUNT
            WriteUInt16BE(ms, 0US)                         ' NSCOUNT
            WriteUInt16BE(ms, CUShort(additionals.Count))  ' ARCOUNT

            For Each rec As DnsRecordSpec In answers
                WriteRecordSpec(ms, rec, ttl, nameOffsets)
            Next

            For Each rec As DnsRecordSpec In additionals
                WriteRecordSpec(ms, rec, ttl, nameOffsets)
            Next

            Return ms.ToArray()

        End Function

        Private Sub WriteRecordSpec(ms As MemoryStream,
                                    rec As DnsRecordSpec,
                                    ttl As UInteger,
                                    nameOffsets As Dictionary(Of String, Integer))

            WriteDnsNameCompressed(ms, rec.Owner, nameOffsets)
            WriteUInt16BE(ms, rec.RType)
            WriteUInt16BE(ms, rec.RClass)
            WriteUInt32BE(ms, ttl)

            ' Placeholder RDLENGTH
            Dim rdLenPos As Long = ms.Position
            WriteUInt16BE(ms, 0US)
            Dim rdataStart As Long = ms.Position

            Select Case rec.RType
                Case TypePtr
                    WriteDnsNameCompressed(ms, rec.TargetName, nameOffsets)

                Case TypeSrv
                    WriteUInt16BE(ms, 0US) ' priority
                    WriteUInt16BE(ms, 0US) ' weight
                    WriteUInt16BE(ms, rec.Port)
                    WriteDnsNameCompressed(ms, rec.TargetName, nameOffsets)

                Case TypeTxt
                    For Each entry As String In rec.TxtEntries
                        Dim b() As Byte = Encoding.UTF8.GetBytes(entry)
                        If b.Length > 255 Then
                            Dim truncated(254) As Byte
                            System.Buffer.BlockCopy(b, 0, truncated, 0, 255)
                            b = truncated
                        End If
                        ms.WriteByte(CByte(b.Length))
                        ms.Write(b, 0, b.Length)
                    Next

                Case TypeA, TypeAaaa
                    Dim ipBytes() As Byte = rec.Address.GetAddressBytes()
                    ms.Write(ipBytes, 0, ipBytes.Length)
            End Select

            Dim rdataEnd As Long = ms.Position
            Dim rdLen As UShort = CUShort(rdataEnd - rdataStart)

            ms.Position = rdLenPos
            WriteUInt16BE(ms, rdLen)
            ms.Position = rdataEnd

        End Sub

        Private Function BuildTxtEntries(printer As SharedPrinterEntry) As List(Of String)

            Dim rp As String = If(String.IsNullOrWhiteSpace(printer.ResourcePath), _settings.ResourcePath, printer.ResourcePath).TrimStart("/"c)
            Dim pdl As String = String.Join(",", _settings.DocumentFormatsSupported)
            Dim entries As New List(Of String)()

            entries.Add("txtvers=1")
            entries.Add("qtotal=1")
            entries.Add("rp=" & rp)
            entries.Add("ty=" & _settings.MakeAndModel)
            entries.Add("product=(" & _settings.MakeAndModel & ")")
            entries.Add("note=" & _settings.Location)
            entries.Add("adminurl=http://" & _hostFqdn & ":" & _settings.Port.ToString() & "/")
            entries.Add("priority=10")
            entries.Add("pdl=" & pdl)
            entries.Add("UUID=" & printer.Uuid)
            entries.Add("Color=" & If(printer.ColorSupported, "T", "F"))
            entries.Add("Duplex=" & If(_settings.DuplexSupported, "T", "F"))
            entries.Add("Copies=" & If(_settings.CopiesSupported, "T", "F"))
            entries.Add("Transparent=T")
            entries.Add("Binary=T")
            entries.Add("TBCP=F")

            Dim hasUrf As Boolean = False

            For Each df As String In _settings.DocumentFormatsSupported
                If String.Equals(df, "image/urf", StringComparison.OrdinalIgnoreCase) Then
                    hasUrf = True
                    Exit For
                End If
            Next

            If hasUrf Then
                Dim urfParts As String = If(printer.ColorSupported, "W8,SRGB24,CP1,RS300-600,V1.4,PQ3-4-5,DM1", "W8,CP1,RS300-600,V1.4,PQ3-4-5,DM1")
                entries.Add("URF=" & urfParts)
            End If

            entries.Add("kind=document")
            entries.Add("air=none")
            entries.Add("usb_MFG=Generic")
            entries.Add("usb_MDL=" & _settings.MakeAndModel)

            Return entries

        End Function

        Private Sub WriteDnsNameCompressed(ms As MemoryStream, name As String, offsets As Dictionary(Of String, Integer))

            Dim clean As String = name.Trim("."c)
            If clean.Length = 0 Then
                ms.WriteByte(0)
                Return
            End If

            Dim labels() As String = clean.Split("."c)

            For i As Integer = 0 To labels.Length - 1
                Dim suffix As String = String.Join(".", labels, i, labels.Length - i)
                Dim existingOffset As Integer = 0

                If offsets.TryGetValue(suffix, existingOffset) AndAlso existingOffset <= &H3FFF Then
                    Dim ptr As UShort = CUShort(&HC000 Or existingOffset)
                    WriteUInt16BE(ms, ptr)
                    Return
                End If

                Dim curPos As Long = ms.Position
                If curPos <= &H3FFF AndAlso Not offsets.ContainsKey(suffix) Then
                    offsets(suffix) = CInt(curPos)
                End If

                Dim b() As Byte = Encoding.UTF8.GetBytes(labels(i))
                Dim writeLen As Integer = Math.Min(63, b.Length)
                ms.WriteByte(CByte(writeLen))
                ms.Write(b, 0, writeLen)
            Next

            ms.WriteByte(0)

        End Sub

        Private Function ReadDnsName(data As Byte(), ByRef offset As Integer) As String

            Dim labels As New List(Of String)()
            Dim jumped As Boolean = False
            Dim jumpOffset As Integer = 0
            Dim guard As Integer = 0

            While offset < data.Length AndAlso guard < 64

                guard += 1

                Dim len As Byte = data(offset)

                If len = 0 Then
                    If Not jumped Then offset += 1
                    Exit While
                ElseIf (len And &HC0) = &HC0 Then

                    If offset + 1 >= data.Length Then Exit While

                    Dim ptr As Integer = ((CInt(len) And &H3F) << 8) Or CInt(data(offset + 1))

                    If Not jumped Then
                        jumpOffset = offset + 2
                        jumped = True
                    End If

                    offset = ptr

                Else

                    offset += 1

                    If offset + len > data.Length Then Exit While

                    labels.Add(Encoding.UTF8.GetString(data, offset, len))
                    offset += len

                End If

            End While

            If jumped Then offset = jumpOffset

            Return String.Join(".", labels.ToArray())

        End Function

        Private Function ReadUInt16BE(buf As Byte(), offset As Integer) As UShort
            Return CUShort((CUInt(buf(offset)) << 8) Or CUInt(buf(offset + 1)))
        End Function

        Private Sub WriteUInt16BE(ms As MemoryStream, value As UShort)
            ms.WriteByte(CByte((value >> 8) And &HFFUS))
            ms.WriteByte(CByte(value And &HFFUS))
        End Sub

        Private Sub WriteUInt32BE(ms As MemoryStream, value As UInteger)
            ms.WriteByte(CByte((value >> 24) And &HFFUI))
            ms.WriteByte(CByte((value >> 16) And &HFFUI))
            ms.WriteByte(CByte((value >> 8) And &HFFUI))
            ms.WriteByte(CByte(value And &HFFUI))
        End Sub

    End Class

End Namespace
