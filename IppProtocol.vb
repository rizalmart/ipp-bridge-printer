Imports System.IO

Namespace IppServer

    Public NotInheritable Class IppTags

        ' Group delimiter tags (RFC 8010)
        Public Const OperationAttributes As Byte = &H1
        Public Const JobAttributes As Byte = &H2
        Public Const EndOfAttributes As Byte = &H3
        Public Const PrinterAttributes As Byte = &H4
        Public Const UnsupportedAttributes As Byte = &H5

        ' Value tags
        Public Const [Integer] As Byte = &H21
        Public Const [Boolean] As Byte = &H22
        Public Const [Enum] As Byte = &H23
        Public Const OctetString As Byte = &H30
        Public Const [DateTime] As Byte = &H31
        Public Const Resolution As Byte = &H32
        Public Const RangeOfInteger As Byte = &H33
        Public Const BegCollection As Byte = &H34
        Public Const TextWithLanguage As Byte = &H35
        Public Const NameWithLanguage As Byte = &H36
        Public Const EndCollection As Byte = &H37
        Public Const TextWithoutLanguage As Byte = &H41
        Public Const NameWithoutLanguage As Byte = &H42
        Public Const Keyword As Byte = &H44
        Public Const Uri As Byte = &H45
        Public Const UriScheme As Byte = &H46
        Public Const Charset As Byte = &H47
        Public Const NaturalLanguage As Byte = &H48
        Public Const MimeMediaType As Byte = &H49
        Public Const MemberAttrName As Byte = &H4A

        Private Sub New()
        End Sub

    End Class

    Public NotInheritable Class IppOperations

        Public Const PrintJob As UShort = &H2US
        Public Const ValidateJob As UShort = &H4US
        Public Const CreateJob As UShort = &H5US
        Public Const SendDocument As UShort = &H6US
        Public Const CancelJob As UShort = &H8US
        Public Const GetJobAttributes As UShort = &H9US
        Public Const GetJobs As UShort = &HAUS
        Public Const GetPrinterAttributes As UShort = &HBUS
        Public Const IdentifyPrinter As UShort = &H3CUS

        Private Sub New()
        End Sub

        Public Shared Function GetName(opId As UShort) As String

            Select Case opId
                Case PrintJob : Return "Print-Job"
                Case ValidateJob : Return "Validate-Job"
                Case CreateJob : Return "Create-Job"
                Case SendDocument : Return "Send-Document"
                Case CancelJob : Return "Cancel-Job"
                Case GetJobAttributes : Return "Get-Job-Attributes"
                Case GetJobs : Return "Get-Jobs"
                Case GetPrinterAttributes : Return "Get-Printer-Attributes"
                Case IdentifyPrinter : Return "Identify-Printer"
                Case Else : Return String.Format("0x{0:X4}", opId)
            End Select

        End Function

    End Class

    Public NotInheritable Class IppStatusCodes

        Public Const SuccessfulOk As UShort = &H0US
        Public Const SuccessfulOkIgnoredOrSubstituted As UShort = &H1US
        Public Const ClientErrorBadRequest As UShort = &H400US
        Public Const ClientErrorNotFound As UShort = &H406US
        Public Const ClientErrorNotPossible As UShort = &H404US
        Public Const ClientErrorDocumentFormatNotSupported As UShort = &H40AUS
        Public Const ServerErrorInternalError As UShort = &H500US
        Public Const ServerErrorOperationNotSupported As UShort = &H501US
        Public Const ServerErrorVersionNotSupported As UShort = &H503US

        Private Sub New()
        End Sub

    End Class

    Public Class IppAttribute

        Public Property GroupTag As Byte
        Public Property ValueTag As Byte
        Public Property Name As String = String.Empty
        Public Property Values As New List(Of Byte())()

        Public Function GetStringValue(Optional index As Integer = 0) As String

            If index < 0 OrElse index >= Values.Count OrElse Values(index) Is Nothing Then
                Return String.Empty
            End If

            Return Encoding.UTF8.GetString(Values(index))

        End Function

        Public Function GetStringValues() As List(Of String)

            Dim result As New List(Of String)()

            For Each raw As Byte() In Values
                If raw IsNot Nothing Then
                    result.Add(Encoding.UTF8.GetString(raw))
                End If
            Next

            Return result

        End Function

        Public Function GetIntValue(Optional defaultValue As Integer = 0) As Integer

            If Values.Count = 0 OrElse Values(0) Is Nothing OrElse Values(0).Length < 4 Then
                Return defaultValue
            End If

            Dim b() As Byte = Values(0)

            Return (CInt(b(0)) << 24) Or (CInt(b(1)) << 16) Or (CInt(b(2)) << 8) Or CInt(b(3))

        End Function

        Public Function GetBoolValue(Optional defaultValue As Boolean = False) As Boolean

            If Values.Count = 0 OrElse Values(0) Is Nothing OrElse Values(0).Length < 1 Then
                Return defaultValue
            End If

            Return Values(0)(0) <> 0

        End Function

    End Class

    Public Class IppRequest

        Public Property VersionMajor As Byte = 1
        Public Property VersionMinor As Byte = 1
        Public Property OperationId As UShort = 0
        Public Property RequestId As Integer = 1
        Public Property Attributes As New List(Of IppAttribute)()
        Public Property DocumentData As Byte() = New Byte() {}

        Public Function FindAttribute(groupTag As Byte, name As String) As IppAttribute

            For Each attr As IppAttribute In Attributes
                If attr.GroupTag = groupTag AndAlso String.Equals(attr.Name, name, StringComparison.OrdinalIgnoreCase) Then
                    Return attr
                End If
            Next

            Return Nothing

        End Function

        Public Function GetStringAttribute(groupTag As Byte, name As String, Optional defaultValue As String = "") As String

            Dim attr As IppAttribute = FindAttribute(groupTag, name)

            If attr Is Nothing OrElse attr.Values.Count = 0 Then
                Return defaultValue
            End If

            Return attr.GetStringValue(0)

        End Function

        Public Function GetIntAttribute(groupTag As Byte, name As String, Optional defaultValue As Integer = 0) As Integer

            Dim attr As IppAttribute = FindAttribute(groupTag, name)

            If attr Is Nothing Then
                Return defaultValue
            End If

            Return attr.GetIntValue(defaultValue)

        End Function

        Public Function GetBoolAttribute(groupTag As Byte, name As String, Optional defaultValue As Boolean = False) As Boolean

            Dim attr As IppAttribute = FindAttribute(groupTag, name)

            If attr Is Nothing Then
                Return defaultValue
            End If

            Return attr.GetBoolValue(defaultValue)

        End Function

        Public Function GetRequestedAttributes() As HashSet(Of String)

            Dim result As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim attr As IppAttribute = FindAttribute(IppTags.OperationAttributes, "requested-attributes")

            If attr IsNot Nothing Then
                For Each v As String In attr.GetStringValues()
                    If Not String.IsNullOrWhiteSpace(v) Then
                        result.Add(v.Trim())
                    End If
                Next
            End If

            Return result

        End Function

    End Class

    Public NotInheritable Class IppParser

        Private Sub New()
        End Sub

        Public Shared Function Parse(raw As Byte()) As IppRequest

            If raw Is Nothing OrElse raw.Length < 9 Then
                Throw New InvalidDataException("IPP request too short.")
            End If

            Dim req As New IppRequest()

            req.VersionMajor = raw(0)
            req.VersionMinor = raw(1)
            req.OperationId = CUShort((CUInt(raw(2)) << 8) Or CUInt(raw(3)))
            req.RequestId = ReadInt32BE(raw, 4)

            Dim pos As Integer = 8
            Dim currentGroup As Byte = 0
            Dim lastAttr As IppAttribute = Nothing

            While pos < raw.Length

                Dim tag As Byte = raw(pos)

                pos += 1

                If tag = IppTags.EndOfAttributes Then
                    Exit While
                End If

                If tag <= &HF Then
                    currentGroup = tag
                    lastAttr = Nothing
                    Continue While
                End If

                If pos + 2 > raw.Length Then
                    Throw New InvalidDataException("Unexpected end of IPP stream reading name-length.")
                End If

                Dim nameLen As Integer = ReadUInt16BE(raw, pos)

                pos += 2

                If pos + nameLen > raw.Length Then
                    Throw New InvalidDataException("Unexpected end of IPP stream reading attribute name.")
                End If

                Dim name As String = If(nameLen > 0, Encoding.UTF8.GetString(raw, pos, nameLen), String.Empty)

                pos += nameLen

                If pos + 2 > raw.Length Then
                    Throw New InvalidDataException("Unexpected end of IPP stream reading value-length.")
                End If

                Dim valLen As Integer = ReadUInt16BE(raw, pos)

                pos += 2

                If pos + valLen > raw.Length Then
                    Throw New InvalidDataException("Unexpected end of IPP stream reading attribute value.")
                End If

                Dim valBytes(valLen - 1) As Byte

                If valLen > 0 Then
                    System.Buffer.BlockCopy(raw, pos, valBytes, 0, valLen)
                End If

                pos += valLen

                If nameLen > 0 Then

                    Dim attr As New IppAttribute()

                    attr.GroupTag = currentGroup
                    attr.ValueTag = tag
                    attr.Name = name
                    attr.Values.Add(valBytes)
                    req.Attributes.Add(attr)
                    lastAttr = attr

                ElseIf lastAttr IsNot Nothing Then
                    lastAttr.Values.Add(valBytes)
                End If

            End While

            If pos < raw.Length Then

                Dim docLen As Integer = raw.Length - pos
                Dim doc(docLen - 1) As Byte

                System.Buffer.BlockCopy(raw, pos, doc, 0, docLen)
                req.DocumentData = doc

            End If

            Return req

        End Function

        Private Shared Function ReadUInt16BE(buf As Byte(), offset As Integer) As Integer
            Return (CInt(buf(offset)) << 8) Or CInt(buf(offset + 1))
        End Function

        Private Shared Function ReadInt32BE(buf As Byte(), offset As Integer) As Integer
            Return (CInt(buf(offset)) << 24) Or (CInt(buf(offset + 1)) << 16) Or (CInt(buf(offset + 2)) << 8) Or CInt(buf(offset + 3))
        End Function

    End Class


    Public Class IppResponseWriter

        Private ReadOnly _ms As New MemoryStream()

        Public Sub New(versionMajor As Byte, versionMinor As Byte, statusCode As UShort, requestId As Integer)

            ' Clamp echoed major version to 1 or 2
            Dim maj As Byte = versionMajor
            Dim min As Byte = versionMinor

            If maj <> 1 AndAlso maj <> 2 Then
                maj = 1
                min = 1
            End If

            _ms.WriteByte(maj)
            _ms.WriteByte(min)
            WriteUInt16BE(statusCode)
            WriteInt32BE(requestId)
            BeginGroup(IppTags.OperationAttributes)
            WriteString(IppTags.Charset, "attributes-charset", "utf-8")
            WriteString(IppTags.NaturalLanguage, "attributes-natural-language", "en")

        End Sub

        Public Sub BeginGroup(groupTag As Byte)
            _ms.WriteByte(groupTag)
        End Sub

        Public Sub WriteString(valueTag As Byte, name As String, value As String)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))
            Dim valBytes() As Byte = Encoding.UTF8.GetBytes(If(value, String.Empty))

            _ms.WriteByte(valueTag)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(CUShort(valBytes.Length))
            _ms.Write(valBytes, 0, valBytes.Length)

        End Sub

        Public Sub WriteStrings(valueTag As Byte, name As String, values As IEnumerable(Of String))

            Dim first As Boolean = True

            For Each v As String In values
                If first Then
                    WriteString(valueTag, name, v)
                    first = False
                Else
                    WriteString(valueTag, String.Empty, v)
                End If
            Next

        End Sub

        Public Sub WriteInt(valueTag As Byte, name As String, value As Integer)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(valueTag)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(4US)
            WriteInt32BE(value)

        End Sub

        Public Sub WriteBool(name As String, value As Boolean)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(IppTags.Boolean)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(1US)
            _ms.WriteByte(If(value, CByte(1), CByte(0)))

        End Sub

        Public Sub WriteRangeOfInt(name As String, lower As Integer, upper As Integer)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(IppTags.RangeOfInteger)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(8US)
            WriteInt32BE(lower)
            WriteInt32BE(upper)

        End Sub

        Public Sub WriteResolution(name As String, crossFeedDpi As Integer, feedDpi As Integer)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(IppTags.Resolution)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(9US)
            WriteInt32BE(crossFeedDpi)
            WriteInt32BE(feedDpi)
            _ms.WriteByte(3) ' dots per inch

        End Sub

        Public Sub WriteDateTime(name As String, dt As DateTime)

            Dim utc As DateTime = dt.ToUniversalTime()
            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(IppTags.DateTime)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(11US)
            WriteUInt16BE(CUShort(utc.Year))
            _ms.WriteByte(CByte(utc.Month))
            _ms.WriteByte(CByte(utc.Day))
            _ms.WriteByte(CByte(utc.Hour))
            _ms.WriteByte(CByte(utc.Minute))
            _ms.WriteByte(CByte(utc.Second))
            _ms.WriteByte(CByte(utc.Millisecond \ 100))
            _ms.WriteByte(AscW("+"c))
            _ms.WriteByte(0)
            _ms.WriteByte(0)

        End Sub

        Public Sub BeginCollection(name As String)

            Dim nameBytes() As Byte = Encoding.UTF8.GetBytes(If(name, String.Empty))

            _ms.WriteByte(IppTags.BegCollection)
            WriteUInt16BE(CUShort(nameBytes.Length))
            _ms.Write(nameBytes, 0, nameBytes.Length)
            WriteUInt16BE(0US)

        End Sub

        Public Sub EndCollection()
            _ms.WriteByte(IppTags.EndCollection)
            WriteUInt16BE(0US)
            WriteUInt16BE(0US)
        End Sub

        Public Sub WriteMemberName(memberName As String)

            Dim valBytes() As Byte = Encoding.UTF8.GetBytes(If(memberName, String.Empty))

            _ms.WriteByte(IppTags.MemberAttrName)
            WriteUInt16BE(0US)
            WriteUInt16BE(CUShort(valBytes.Length))
            _ms.Write(valBytes, 0, valBytes.Length)

        End Sub

        Public Sub WriteMemberInt(memberName As String, value As Integer)
            WriteMemberName(memberName)
            WriteInt(IppTags.Integer, String.Empty, value)
        End Sub

        Public Sub WriteMemberString(memberName As String, valueTag As Byte, value As String)
            WriteMemberName(memberName)
            WriteString(valueTag, String.Empty, value)
        End Sub

        Public Sub WriteMediaSizeCollection(attrName As String, xDim As Integer, yDim As Integer)
            BeginCollection(attrName)
            WriteMemberInt("x-dimension", xDim)
            WriteMemberInt("y-dimension", yDim)
            EndCollection()
        End Sub

        Public Sub WriteMediaCol(attrName As String, xDim As Integer, yDim As Integer, mediaSource As String, mediaType As String, margin As Integer)

            BeginCollection(attrName)
            WriteMemberName("media-size")
            BeginCollection(String.Empty)
            WriteMemberInt("x-dimension", xDim)
            WriteMemberInt("y-dimension", yDim)
            EndCollection()
            WriteMemberInt("media-top-margin", margin)
            WriteMemberInt("media-left-margin", margin)
            WriteMemberInt("media-right-margin", margin)
            WriteMemberInt("media-bottom-margin", margin)

            If Not String.IsNullOrEmpty(mediaSource) Then
                WriteMemberString("media-source", IppTags.Keyword, mediaSource)
            End If

            If Not String.IsNullOrEmpty(mediaType) Then
                WriteMemberString("media-type", IppTags.Keyword, mediaType)
            End If

            EndCollection()

        End Sub

        Public Function ToByteArray() As Byte()

            _ms.WriteByte(IppTags.EndOfAttributes)
            Return _ms.ToArray()

        End Function

        Private Sub WriteUInt16BE(value As UShort)
            _ms.WriteByte(CByte((value >> 8) And &HFFUS))
            _ms.WriteByte(CByte(value And &HFFUS))
        End Sub

        Private Sub WriteInt32BE(value As Integer)
            _ms.WriteByte(CByte((value >> 24) And &HFF))
            _ms.WriteByte(CByte((value >> 16) And &HFF))
            _ms.WriteByte(CByte((value >> 8) And &HFF))
            _ms.WriteByte(CByte(value And &HFF))
        End Sub

    End Class

End Namespace
