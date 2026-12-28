Imports System.IO
Imports System.Security.Cryptography

Namespace IppServer

    Public Class ServerSettings
        ' [Server]
        Public Property BindAddress As String = "0.0.0.0"
        Public Property Port As Integer = 631
        Public Property ResourcePath As String = "/ipp/print"
        Public Property TempDir As String = "spool_temp"
        Public Property RunInBackground As Boolean = False

        ' [Printer]
        Public Property TargetPrinterName As String = String.Empty
        Public Property DisplayName As String = "{printer} on {host}"
        Public Property Location As String = "Local Network"
        Public Property MakeAndModel As String = "IPP Bridge Printer"
        Public Property Info As String = "IPP Bridge Printer (Postscript/Ghostscript)"
        Public Property Uuid As String = String.Empty
        Public Property ColorSupported As Boolean = True
        Public Property DuplexSupported As Boolean = False
        Public Property CopiesSupported As Boolean = True
        Public Property MediaDefault As String = "iso_a4_210x297mm"
        Public Property MediaSupported As String() = New String() {"iso_a4_210x297mm", "na_letter_8.5x11in", "na_legal_8.5x14in"}
        Public Property DocumentFormatsSupported As String() = New String() {
            "application/pdf",
            "image/jpeg",
            "image/png",
            "text/plain",
            "application/octet-stream"
        }

        ' [Rendering]
        Public Property PrintMode As String = "Auto"
        Public Property AutoSaveForMicrosoftPdf As Boolean = True
        Public Property PdfOutputDir As String = "output_pdfs"
        Public Property PdfPrintTool As String = "auto"
        Public Property PdfPrintArgs As String = "-q -dQUIET -dPrinted -dBATCH -dNOPAUSE -dNOSAFER -dNoCancel -sDEVICE=mswinpr2 -sOutputFile=""%printer%{printer}"" ""{file}"""
        Public Property PdfPrintSuccessExitCodes As String = "0"
        Public Property NormalizeWithGhostscript As Boolean = True
        Public Property NormalizePaperSize As String = "a4"
        Public Property NormalizeFitPage As Boolean = True
        Public Property NormalizePdfCompatibility As String = "1.4"
        Public Property NormalizeResolutionDpi As Integer = 300
        Public Property AllowTempFileForGhostscript As Boolean = False
        Public Property PdfPrintTimeoutSeconds As Integer = 90

        ' [DotMatrix]
        Public Property DotMatrixAutoDetect As Boolean = True
        Public Property DotMatrixEnableEscP As Boolean = True
        Public Property DotMatrixNormalizeCrLf As Boolean = True
        Public Property DotMatrixCondensed As Boolean = False
        Public Property DotMatrixQuality As String = "draft"
        Public Property DotMatrixFormFeed As Boolean = True

        ' [Discovery]
        Public Property EnableMdns As Boolean = True
        Public Property EnableWsd As Boolean = True
        Public Property ServiceName As String = "{printer} on {host}"
        Public Property Hostname As String = String.Empty
        Public Property AdvertiseUniversalSubType As Boolean = True
        Public Property AdvertiseIpAddress As String = String.Empty
        Public Property TtlSeconds As Integer = 120

        ' [Logging]
        Public Property LogLevel As String = "ERROR"
        Public Property LogFile As String = "ippserver.log"
        Public Property LogToConsole As Boolean = True

    End Class

    Public Class SharedPrinterEntry
        Public Property TargetPrinterName As String = String.Empty
        Public Property Slug As String = String.Empty
        Public Property ResourcePath As String = "/ipp/print"
        Public Property WsdDevicePath As String = "/wsd/device"
        Public Property WsdPrintPath As String = "/wsd/print"
        Public Property DisplayName As String = String.Empty
        Public Property ServiceName As String = String.Empty
        Public Property Uuid As String = String.Empty
        Public Property ColorSupported As Boolean = True
    End Class

    Public Class IniConfig

        Private ReadOnly _sections As New Dictionary(Of String, Dictionary(Of String, String))(StringComparer.OrdinalIgnoreCase)
        Private ReadOnly _syncLock As New Object()
        Private ReadOnly _filePath As String

        Public ReadOnly Property FilePath As String

            Get
                Return _filePath
            End Get

        End Property

        Public Sub New(path As String)

            _filePath = path

            Load()

        End Sub

        Public Sub Load()

            SyncLock _syncLock

                _sections.Clear()

                If Not File.Exists(_filePath) Then
                    Return
                End If

                Dim currentSection As String = String.Empty
                Dim lines() As String = File.ReadAllLines(_filePath, Encoding.UTF8)

                For Each rawLine As String In lines

                    Dim line As String = rawLine.Trim()

                    If line.Length = 0 OrElse line.StartsWith(";") OrElse line.StartsWith("#") Then
                        Continue For
                    End If

                    If line.StartsWith("[") AndAlso line.EndsWith("]") Then

                        currentSection = line.Substring(1, line.Length - 2).Trim()

                        If Not _sections.ContainsKey(currentSection) Then
                            _sections(currentSection) = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
                        End If

                    Else

                        Dim eqIndex As Integer = line.IndexOf("="c)

                        If eqIndex > 0 Then

                            Dim key As String = line.Substring(0, eqIndex).Trim()
                            Dim val As String = line.Substring(eqIndex + 1).Trim()

                            If Not _sections.ContainsKey(currentSection) Then
                                _sections(currentSection) = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
                            End If

                            _sections(currentSection)(key) = val

                        End If

                    End If
                Next

            End SyncLock

        End Sub

        Public Function GetValue(section As String, key As String, defaultValue As String) As String

            SyncLock _syncLock

                Dim sec As Dictionary(Of String, String) = Nothing

                If _sections.TryGetValue(section, sec) Then

                    Dim val As String = Nothing

                    If sec.TryGetValue(key, val) Then
                        Return val
                    End If

                End If

                Return defaultValue

            End SyncLock

        End Function

        Public Function GetInt(section As String, key As String, defaultValue As Integer) As Integer

            Dim raw As String = GetValue(section, key, String.Empty)
            Dim parsed As Integer

            If Integer.TryParse(raw, parsed) Then
                Return parsed
            End If

            Return defaultValue

        End Function

        Public Function GetBool(section As String, key As String, defaultValue As Boolean) As Boolean

            Dim raw As String = GetValue(section, key, String.Empty).Trim().ToLowerInvariant()

            If raw = "true" OrElse raw = "1" OrElse raw = "yes" OrElse raw = "on" Then
                Return True
            ElseIf raw = "false" OrElse raw = "0" OrElse raw = "no" OrElse raw = "off" Then
                Return False
            End If

            Return defaultValue

        End Function

        Public Function GetList(section As String, key As String, defaultValues As String()) As String()

            Dim raw As String = GetValue(section, key, String.Empty)

            If String.IsNullOrWhiteSpace(raw) Then
                Return defaultValues
            End If

            Dim parts() As String = raw.Split(","c)
            Dim result As New List(Of String)()

            For Each p As String In parts

                Dim trimmed As String = p.Trim()

                If trimmed.Length > 0 Then
                    result.Add(trimmed)
                End If

            Next

            If result.Count = 0 Then
                Return defaultValues
            End If

            Return result.ToArray()

        End Function

        Public Sub SetValueAndPersist(section As String, key As String, value As String)

            SyncLock _syncLock

                Dim sec As Dictionary(Of String, String) = Nothing

                If Not _sections.TryGetValue(section, sec) Then
                    sec = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
                    _sections(section) = sec
                End If

                sec(key) = value

                If Not File.Exists(_filePath) Then
                    Return
                End If

                Dim lines As New List(Of String)(File.ReadAllLines(_filePath, Encoding.UTF8))
                Dim currentSection As String = String.Empty
                Dim updated As Boolean = False
                Dim sectionHeaderIndex As Integer = -1

                For i As Integer = 0 To lines.Count - 1

                    Dim trimmed As String = lines(i).Trim()

                    If trimmed.StartsWith("[") AndAlso trimmed.EndsWith("]") Then

                        currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim()

                        If String.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase) Then
                            sectionHeaderIndex = i
                        End If

                    ElseIf String.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase) AndAlso Not trimmed.StartsWith(";") AndAlso Not trimmed.StartsWith("#") Then

                        Dim eqIndex As Integer = trimmed.IndexOf("="c)

                        If eqIndex > 0 Then

                            Dim k As String = trimmed.Substring(0, eqIndex).Trim()

                            If String.Equals(k, key, StringComparison.OrdinalIgnoreCase) Then
                                lines(i) = key & "=" & value
                                updated = True
                                Exit For
                            End If

                        End If

                    End If

                Next

                If Not updated Then

                    If sectionHeaderIndex >= 0 Then
                        lines.Insert(sectionHeaderIndex + 1, key & "=" & value)
                    Else
                        lines.Add(String.Empty)
                        lines.Add("[" & section & "]")
                        lines.Add(key & "=" & value)
                    End If

                End If

                File.WriteAllLines(_filePath, lines.ToArray(), Encoding.UTF8)

            End SyncLock

        End Sub

        Public Shared Function ExpandNameTemplate(template As String, printerName As String, hostName As String) As String

            Dim cleanPrinter As String = If(String.IsNullOrWhiteSpace(printerName), "IPP Printer", printerName.Trim())
            Dim cleanHost As String = If(String.IsNullOrWhiteSpace(hostName), Environment.MachineName, hostName.Trim())
            Dim raw As String = If(String.IsNullOrWhiteSpace(template), "{printer} on {host}", template.Trim())
            Dim expanded As String = raw.Replace("{printer}", cleanPrinter).Replace("{host}", cleanHost)

            ' Collapse any accidental double spaces
            While expanded.Contains("  ")
                expanded = expanded.Replace("  ", " ")
            End While

            Return expanded.Trim()

        End Function

        Public Shared Sub ApplyResolvedNames(settings As ServerSettings, targetPrinterName As String)

            Dim hostDisplay As String = Environment.MachineName

            settings.DisplayName = ExpandNameTemplate(settings.DisplayName, targetPrinterName, hostDisplay)
            settings.ServiceName = ExpandNameTemplate(settings.ServiceName, targetPrinterName, hostDisplay)

        End Sub

        Public Shared Function ParseTargetPrinterNames(raw As String) As List(Of String)

            Dim result As New List(Of String)()

            If String.IsNullOrWhiteSpace(raw) Then
                Return result
            End If

            Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
            Dim parts() As String = raw.Split(New Char() {","c, ";"c}, StringSplitOptions.RemoveEmptyEntries)

            For Each p As String In parts

                Dim trimmed As String = p.Trim()

                If trimmed.Length > 0 AndAlso seen.Add(trimmed) Then
                    result.Add(trimmed)
                End If

            Next

            Return result

        End Function

        Public Shared Function SlugifyPrinterName(name As String) As String

            If String.IsNullOrWhiteSpace(name) Then
                Return "printer"
            End If

            Dim sb As New StringBuilder()
            Dim prevDash As Boolean = False

            For Each ch As Char In name.Trim().ToLowerInvariant()

                If (ch >= "a"c AndAlso ch <= "z"c) OrElse (ch >= "0"c AndAlso ch <= "9"c) Then
                    sb.Append(ch)
                    prevDash = False
                Else
                    If Not prevDash AndAlso sb.Length > 0 Then
                        sb.Append("-"c)
                        prevDash = True
                    End If
                End If

            Next

            Dim slug As String = sb.ToString().Trim("-"c)

            If slug.Length = 0 Then
                Return "printer"
            End If

            Return slug

        End Function

        Public Shared Function DerivePrinterUuid(baseUuid As String, printerName As String) As String

            Dim seed As String = If(baseUuid, String.Empty).Trim() & "|" & If(printerName, String.Empty).Trim().ToLowerInvariant()
            Dim data() As Byte = Encoding.UTF8.GetBytes(seed)

            Using md5 As MD5 = MD5.Create()
                Dim hash() As Byte = md5.ComputeHash(data)
                ' Set RFC 4122 version 3 / variant bits
                hash(6) = CByte((hash(6) And &HF) Or &H30)
                hash(8) = CByte((hash(8) And &H3F) Or &H80)
                Dim g As New Guid(hash)
                Return g.ToString("D")
            End Using

        End Function

        Public Shared Function IsDotMatrixPrinterName(printerName As String) As Boolean

            If String.IsNullOrWhiteSpace(printerName) Then
                Return False
            End If

            Dim lower As String = printerName.ToLowerInvariant()
            Dim tokens() As String = New String() {
                "lx-", "lq-", "fx-", "dfx-", "esc/p", "generic / text only",
                "okidata", "dot matrix", "dot-matrix", "ml-"
            }

            For Each t As String In tokens
                If lower.Contains(t) Then
                    Return True
                End If
            Next

            Return False

        End Function


        Public Shared Function BuildDefaultAliasPrinter(settings As ServerSettings,
                                                        defaultPrinterName As String,
                                                        displayNameTemplate As String,
                                                        serviceNameTemplate As String) As SharedPrinterEntry

            Dim hostDisplay As String = Environment.MachineName
            Dim baseIppPath As String = If(String.IsNullOrWhiteSpace(settings.ResourcePath), "/ipp/print", settings.ResourcePath.Trim()).TrimEnd("/"c)

            If Not baseIppPath.StartsWith("/") Then
                baseIppPath = "/" & baseIppPath
            End If

            Dim pName As String = If(defaultPrinterName, String.Empty).Trim()
            Dim entry As New SharedPrinterEntry()

            entry.TargetPrinterName = pName
            entry.Slug = String.Empty
            entry.ResourcePath = baseIppPath
            entry.WsdDevicePath = "/wsd/device"
            entry.WsdPrintPath = "/wsd/print"
            entry.DisplayName = ExpandNameTemplate(displayNameTemplate, pName, hostDisplay)
            entry.ServiceName = ExpandNameTemplate(serviceNameTemplate, pName, hostDisplay)
            entry.Uuid = settings.Uuid

            If settings.DotMatrixAutoDetect AndAlso IsDotMatrixPrinterName(pName) Then
                entry.ColorSupported = False
            Else
                entry.ColorSupported = settings.ColorSupported
            End If

            Return entry

        End Function

        Public Shared Function BuildSharedPrinters(settings As ServerSettings,
                                                   targetPrinterNames As List(Of String),
                                                   displayNameTemplate As String,
                                                   serviceNameTemplate As String) As List(Of SharedPrinterEntry)

            Dim result As New List(Of SharedPrinterEntry)()
            Dim hostDisplay As String = Environment.MachineName
            Dim baseIppPath As String = If(String.IsNullOrWhiteSpace(settings.ResourcePath), "/ipp/print", settings.ResourcePath.Trim()).TrimEnd("/"c)

            If Not baseIppPath.StartsWith("/") Then
                baseIppPath = "/" & baseIppPath
            End If

            Dim effectiveNames As New List(Of String)()

            If targetPrinterNames IsNot Nothing Then
                For Each n As String In targetPrinterNames
                    If Not String.IsNullOrWhiteSpace(n) Then
                        effectiveNames.Add(n.Trim())
                    End If
                Next
            End If

            If effectiveNames.Count = 0 Then
                effectiveNames.Add(String.Empty)
            End If

            Dim isMulti As Boolean = (effectiveNames.Count > 1)
            Dim usedSlugs As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

            For i As Integer = 0 To effectiveNames.Count - 1

                Dim pName As String = effectiveNames(i)
                Dim entry As New SharedPrinterEntry()

                entry.TargetPrinterName = pName
                entry.DisplayName = ExpandNameTemplate(displayNameTemplate, pName, hostDisplay)
                entry.ServiceName = ExpandNameTemplate(serviceNameTemplate, pName, hostDisplay)

                If settings.DotMatrixAutoDetect AndAlso IsDotMatrixPrinterName(pName) Then
                    entry.ColorSupported = False
                Else
                    entry.ColorSupported = settings.ColorSupported
                End If

                If isMulti Then
                    Dim baseSlug As String = SlugifyPrinterName(pName)
                    Dim slug As String = baseSlug
                    Dim suffix As Integer = 2

                    While Not usedSlugs.Add(slug)
                        slug = baseSlug & "-" & suffix.ToString()
                        suffix += 1
                    End While

                    entry.Slug = slug
                    entry.ResourcePath = baseIppPath & "/" & slug
                    entry.WsdDevicePath = "/wsd/device/" & slug
                    entry.WsdPrintPath = "/wsd/print/" & slug
                    entry.Uuid = DerivePrinterUuid(settings.Uuid, pName)
                Else
                    entry.Slug = String.Empty
                    entry.ResourcePath = baseIppPath
                    entry.WsdDevicePath = "/wsd/device"
                    entry.WsdPrintPath = "/wsd/print"
                    entry.Uuid = settings.Uuid
                End If

                result.Add(entry)

            Next

            Return result

        End Function

        Public Shared Function LoadOrCreateSettings(iniPath As String) As ServerSettings

            If Not File.Exists(iniPath) Then
                WriteDefaultIni(iniPath)
            End If

            Dim ini As New IniConfig(iniPath)
            Dim s As New ServerSettings()

            ' [Server]
            s.BindAddress = ini.GetValue("Server", "BindAddress", s.BindAddress)
            s.Port = ini.GetInt("Server", "Port", s.Port)
            s.ResourcePath = ini.GetValue("Server", "ResourcePath", s.ResourcePath)

            If Not s.ResourcePath.StartsWith("/") Then
                s.ResourcePath = "/" & s.ResourcePath
            End If

            s.TempDir = ini.GetValue("Server", "TempDir", s.TempDir)
            s.RunInBackground = ini.GetBool("Server", "RunInBackground", s.RunInBackground)

            ' [Printer]
            s.TargetPrinterName = ini.GetValue("Printer", "TargetPrinterName", s.TargetPrinterName)
            s.DisplayName = ini.GetValue("Printer", "DisplayName", s.DisplayName)
            s.Location = ini.GetValue("Printer", "Location", s.Location)
            s.MakeAndModel = ini.GetValue("Printer", "MakeAndModel", s.MakeAndModel)
            s.Info = ini.GetValue("Printer", "Info", s.Info)
            s.Uuid = ini.GetValue("Printer", "Uuid", String.Empty)

            If String.IsNullOrWhiteSpace(s.Uuid) Then
                s.Uuid = Guid.NewGuid().ToString("D")
                ini.SetValueAndPersist("Printer", "Uuid", s.Uuid)
            End If

            s.ColorSupported = ini.GetBool("Printer", "ColorSupported", s.ColorSupported)
            s.DuplexSupported = ini.GetBool("Printer", "DuplexSupported", s.DuplexSupported)
            s.CopiesSupported = ini.GetBool("Printer", "CopiesSupported", s.CopiesSupported)
            s.MediaDefault = ini.GetValue("Printer", "MediaDefault", s.MediaDefault)
            s.MediaSupported = ini.GetList("Printer", "MediaSupported", s.MediaSupported)
            s.DocumentFormatsSupported = ini.GetList("Printer", "DocumentFormatsSupported", s.DocumentFormatsSupported)

            ' [Rendering]
            s.PrintMode = ini.GetValue("Rendering", "PrintMode", s.PrintMode)
            s.AutoSaveForMicrosoftPdf = ini.GetBool("Rendering", "AutoSaveForMicrosoftPdf", s.AutoSaveForMicrosoftPdf)
            s.PdfOutputDir = ini.GetValue("Rendering", "PdfOutputDir", s.PdfOutputDir)
            s.PdfPrintTool = ini.GetValue("Rendering", "PdfPrintTool", s.PdfPrintTool)
            s.PdfPrintArgs = ini.GetValue("Rendering", "PdfPrintArgs", s.PdfPrintArgs)
            s.PdfPrintSuccessExitCodes = ini.GetValue("Rendering", "PdfPrintSuccessExitCodes", s.PdfPrintSuccessExitCodes)
            s.NormalizeWithGhostscript = ini.GetBool("Rendering", "NormalizeWithGhostscript", s.NormalizeWithGhostscript)
            s.NormalizePaperSize = ini.GetValue("Rendering", "NormalizePaperSize", s.NormalizePaperSize)
            s.NormalizeFitPage = ini.GetBool("Rendering", "NormalizeFitPage", s.NormalizeFitPage)
            s.NormalizePdfCompatibility = ini.GetValue("Rendering", "NormalizePdfCompatibility", s.NormalizePdfCompatibility)
            s.NormalizeResolutionDpi = ini.GetInt("Rendering", "NormalizeResolutionDpi", s.NormalizeResolutionDpi)
            s.AllowTempFileForGhostscript = ini.GetBool("Rendering", "AllowTempFileForGhostscript", s.AllowTempFileForGhostscript)
            s.PdfPrintTimeoutSeconds = Math.Max(15, ini.GetInt("Rendering", "PdfPrintTimeoutSeconds", s.PdfPrintTimeoutSeconds))

            ' [DotMatrix]
            s.DotMatrixAutoDetect = ini.GetBool("DotMatrix", "AutoDetectByName", s.DotMatrixAutoDetect)
            s.DotMatrixEnableEscP = ini.GetBool("DotMatrix", "EnableEscP", s.DotMatrixEnableEscP)
            s.DotMatrixNormalizeCrLf = ini.GetBool("DotMatrix", "NormalizeCrLf", s.DotMatrixNormalizeCrLf)
            s.DotMatrixCondensed = ini.GetBool("DotMatrix", "Condensed", s.DotMatrixCondensed)
            s.DotMatrixQuality = ini.GetValue("DotMatrix", "Quality", s.DotMatrixQuality).Trim().ToLowerInvariant()
            s.DotMatrixFormFeed = ini.GetBool("DotMatrix", "FormFeedAfterJob", s.DotMatrixFormFeed)

            ' [Discovery]
            s.EnableMdns = ini.GetBool("Discovery", "EnableMdns", s.EnableMdns)
            s.EnableWsd = ini.GetBool("Discovery", "EnableWsd", s.EnableWsd)
            s.ServiceName = ini.GetValue("Discovery", "ServiceName", s.ServiceName)
            s.Hostname = ini.GetValue("Discovery", "Hostname", String.Empty)

            If String.IsNullOrWhiteSpace(s.Hostname) Then
                s.Hostname = Environment.MachineName.ToLowerInvariant()
            End If

            s.AdvertiseUniversalSubType = ini.GetBool("Discovery", "AdvertiseUniversalSubType", s.AdvertiseUniversalSubType)
            s.AdvertiseIpAddress = ini.GetValue("Discovery", "AdvertiseIpAddress", String.Empty)
            s.TtlSeconds = Math.Max(30, ini.GetInt("Discovery", "TtlSeconds", s.TtlSeconds))

            ' [Logging]
            s.LogLevel = ini.GetValue("Logging", "LogLevel", s.LogLevel).ToUpperInvariant()
            s.LogFile = ini.GetValue("Logging", "LogFile", s.LogFile)
            s.LogToConsole = ini.GetBool("Logging", "LogToConsole", s.LogToConsole)

            Return s

        End Function

        Private Shared Sub WriteDefaultIni(iniPath As String)

            Dim windowsDir As String = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            Dim systemDrive As String = Path.GetPathRoot(windowsDir) ' e.g., "C:\"

            Dim sb As New StringBuilder()

            sb.AppendLine("[Server]")
            sb.AppendLine("; IP address to bind. Use 0.0.0.0 to accept connections on all network interfaces.")
            sb.AppendLine("BindAddress=0.0.0.0")
            sb.AppendLine()
            sb.AppendLine("; Standard IPP port is 631. Use 8631 if port 631 is already in use.")
            sb.AppendLine("Port=631")
            sb.AppendLine()
            sb.AppendLine("; IPP URI resource path (leading slash required)")
            sb.AppendLine("ResourcePath=/ipp/print")
            sb.AppendLine()
            sb.AppendLine("; Directory for temporary job spool files")
            sb.AppendLine("TempDir=spool_temp")
            sb.AppendLine()
            sb.AppendLine("; true = hide console window on launch and run silently in the background (override with --console)")
            sb.AppendLine("RunInBackground=false")
            sb.AppendLine()
            sb.AppendLine()
            sb.AppendLine("[Printer]")
            sb.AppendLine("; Exact Windows printer name(s) as shown in Control Panel / Devices and Printers.")
            sb.AppendLine("; Leave blank to follow the Windows default printer, specify ONE printer (/ipp/print & /wsd/print),")
            sb.AppendLine("; or separate multiple printers with commas or semicolons (/ipp/print/<slug> & /wsd/print/<slug>).")
            sb.AppendLine(";TargetPrinterName=Microsoft Print to PDF")
            sb.AppendLine(";TargetPrinterName=EPSON L3210 Series")
            sb.AppendLine(";TargetPrinterName=Canon G3010 series")
            sb.AppendLine(";TargetPrinterName=Brother DCP-T520W Printer")
            sb.AppendLine(";TargetPrinterName=EPSON LX-310 ESC/P")
            sb.AppendLine(";TargetPrinterName=EPSON LQ-310 ESC/P2")
            sb.AppendLine(";TargetPrinterName=EPSON LX-300+ /II")
            sb.AppendLine()
            sb.AppendLine("; Friendly name advertised via IPP (supports {printer} and {host} placeholders)")
            sb.AppendLine("; Example: Microsoft Print to PDF on MY-PC")
            sb.AppendLine("DisplayName={printer} on {host}")
            sb.AppendLine("Location=Local Office")
            sb.AppendLine("MakeAndModel=IPP Bridge Printer")
            sb.AppendLine("Info=IPP Bridge Printer (Postscript/Ghostscript)")
            sb.AppendLine()
            sb.AppendLine("; Persistent UUID (leave blank to auto-generate and save on first run)")
            sb.AppendLine("Uuid=" & Guid.NewGuid().ToString("D"))
            sb.AppendLine()
            sb.AppendLine("; Capabilities advertised to IPP clients (set ColorSupported=false for dot matrix printers)")
            sb.AppendLine("ColorSupported=true")
            sb.AppendLine("DuplexSupported=false")
            sb.AppendLine("CopiesSupported=true")
            sb.AppendLine("MediaDefault=iso_a4_210x297mm")
            sb.AppendLine("MediaSupported=iso_a4_210x297mm,na_letter_8.5x11in,na_legal_8.5x14in")
            sb.AppendLine()
            sb.AppendLine("; Keep application/pdf first so Linux/macOS/Windows/Android prefer PDF and fall back to image/pwg-raster or image/urf;")
            sb.AppendLine("; text/plain and application/octet-stream are routed raw ESC/P for dot matrix printers.")
            sb.AppendLine("DocumentFormatsSupported=application/pdf,image/pwg-raster,image/urf,image/jpeg,image/png,text/plain,application/octet-stream")
            sb.AppendLine()
            sb.AppendLine()
            sb.AppendLine("[Rendering]")
            sb.AppendLine("; PrintMode:")
            sb.AppendLine(";   Auto      = Auto-detects Epson/dot matrix printers (uses ESC/P RAW for text/plain & octet-stream),")
            sb.AppendLine(";               GDI for images/text on inkjet/PDF printers, and PDF helper for PDFs.")
            sb.AppendLine(";   DotMatrix = Forces ESC/P RAW mode for text/plain and octet-stream; PDF/images still use driver/helper.")
            sb.AppendLine(";   Gdi       = Forces GDI/PDF helper mode, rejects unknown RAW formats.")
            sb.AppendLine(";   Raw       = Direct WinSpooler RAW passthrough for everything.")
            sb.AppendLine("PrintMode=Auto")
            sb.AppendLine()
            sb.AppendLine("; When TargetPrinterName is ""Microsoft Print to PDF"", save output directly to PdfOutputDir")
            sb.AppendLine("; without popping up an interactive Windows ""Save As"" dialog.")
            sb.AppendLine("AutoSaveForMicrosoftPdf=true")
            sb.AppendLine("PdfOutputDir=output_pdfs")
            sb.AppendLine()
            sb.AppendLine("; Silent PDF-to-printer executable (Ghostscript) for Epson L-series, Canon CIS, Brother DCP, and PDF jobs on dot matrix printers.")
            sb.AppendLine("; Set to ""auto"" to detect gswin64c.exe / gswin32c.exe in app folder, tools\, Program Files\gs\gs*\bin, or PATH.")
            sb.AppendLine("PdfPrintTool=auto")
            sb.AppendLine()
            sb.AppendLine("; Arguments template ({printer} and {file} are replaced automatically).")
            sb.AppendLine("PdfPrintArgs=-q -dQUIET -dPrinted -dBATCH -dNOPAUSE -dNOSAFER -dNoCancel -sDEVICE=mswinpr2 -sOutputFile=""%printer%{printer}"" ""{file}""")
            sb.AppendLine()
            sb.AppendLine("; Comma-separated exit codes treated as success")
            sb.AppendLine("PdfPrintSuccessExitCodes=0")
            sb.AppendLine()
            sb.AppendLine("; Normalize PDF and image jobs through Ghostscript pdfwrite before sending to Windows print spooler")
            sb.AppendLine("NormalizeWithGhostscript=true")
            sb.AppendLine()
            sb.AppendLine("; Target paper size for normalization: a4, letter, legal (leave blank to preserve source page size)")
            sb.AppendLine("NormalizePaperSize=a4")
            sb.AppendLine()
            sb.AppendLine("; Scale content to fit target page during normalization")
            sb.AppendLine("NormalizeFitPage=true")
            sb.AppendLine()
            sb.AppendLine("; PDF compatibility level produced by Ghostscript normalizer (1.4 is safest for older drivers)")
            sb.AppendLine("NormalizePdfCompatibility=1.4")
            sb.AppendLine()
            sb.AppendLine("; Raster/transparency flattening resolution in DPI")
            sb.AppendLine("NormalizeResolutionDpi=300")
            sb.AppendLine()
            sb.AppendLine("; false = keep physical printer jobs completely in memory (Ghostscript reads stdin, images/text use GDI/ESC-P)")
            sb.AppendLine("; true  = write temporary PDF files to spool_temp before calling Ghostscript")
            sb.AppendLine("AllowTempFileForGhostscript=false")
            sb.AppendLine()
            sb.AppendLine("; Optional SumatraPDF alternative example:")
            sb.AppendLine(";PdfPrintTool=tools\SumatraPDF.exe")
            sb.AppendLine(";PdfPrintArgs=-print-to ""{printer}"" -silent ""{file}""")
            sb.AppendLine("PdfPrintTimeoutSeconds=90")
            sb.AppendLine()
            sb.AppendLine()
            sb.AppendLine("[DotMatrix]")
            sb.AppendLine("; Auto-detect dot matrix printers by Windows name (LX-, LQ-, FX-, DFX-, ESC/P, Generic / Text Only, Okidata, etc.)")
            sb.AppendLine("AutoDetectByName=true")
            sb.AppendLine()
            sb.AppendLine("; Prepend Epson ESC/P init sequence (ESC @), quality, and condensed mode for text/plain jobs")
            sb.AppendLine("EnableEscP=true")
            sb.AppendLine()
            sb.AppendLine("; Convert Unix LF (\n) line endings to CR+LF (\r\n) to prevent stair-stepping on Epson dot matrix printers")
            sb.AppendLine("NormalizeCrLf=true")
            sb.AppendLine()
            sb.AppendLine("; false = standard 10 CPI, true = condensed 17 CPI")
            sb.AppendLine("Condensed=false")
            sb.AppendLine()
            sb.AppendLine("; draft or nlq (Near Letter Quality)")
            sb.AppendLine("Quality=draft")
            sb.AppendLine()
            sb.AppendLine("; Send Form Feed (0x0C) after each text/plain job to advance tractor/continuous paper")
            sb.AppendLine("FormFeedAfterJob=true")
            sb.AppendLine()
            sb.AppendLine()
            sb.AppendLine("[Discovery]")
            sb.AppendLine("; Broadcast mDNS / DNS-SD (_ipp._tcp.local) for Windows 10/11 and Android discovery")
            sb.AppendLine("EnableMdns=true")
            sb.AppendLine()
            sb.AppendLine("; Broadcast WSD / WS-Discovery (UDP 3702, 239.255.255.250) for Windows network printer discovery")
            sb.AppendLine("EnableWsd=true")
            sb.AppendLine()
            sb.AppendLine("; Advertised mDNS instance name (supports {printer} and {host} placeholders; leave blank for '{printer} on {host}')")
            sb.AppendLine("; Avoid dots; kept within the 63-byte DNS-SD label limit automatically.")
            sb.AppendLine("ServiceName={printer} on {host}")
            sb.AppendLine()
            sb.AppendLine("; Local mDNS hostname without .local suffix (leave blank to use Windows computer name)")
            sb.AppendLine("Hostname=")
            sb.AppendLine()
            sb.AppendLine("; Advertise _universal._sub._ipp._tcp.local for Mopria / Android / AirPrint compatibility")
            sb.AppendLine("AdvertiseUniversalSubType=true")
            sb.AppendLine()
            sb.AppendLine("; Optional explicit IPv4 address to advertise (leave blank to auto-detect active LAN IPv4)")
            sb.AppendLine("AdvertiseIpAddress=")
            sb.AppendLine()
            sb.AppendLine("; DNS-SD record TTL in seconds")
            sb.AppendLine("TtlSeconds=120")
            sb.AppendLine()
            sb.AppendLine("[Logging]")
            sb.AppendLine("; DEBUG, INFO, WARN, ERROR")
            sb.AppendLine("LogLevel=ERROR")
            sb.AppendLine("LogFile=logs\ippserver.log")
            sb.AppendLine("LogToConsole=false")

            File.WriteAllText(iniPath, sb.ToString(), Encoding.UTF8)

        End Sub

    End Class

End Namespace
