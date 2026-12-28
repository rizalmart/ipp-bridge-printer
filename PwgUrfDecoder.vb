Imports System.Drawing
Imports System.Drawing.Imaging
Imports System.IO
Imports System.Runtime.InteropServices

Namespace IppServer
    ''' <summary>
    ''' Pure VB.NET (.NET Framework 4.5) decoder for PWG Raster (image/pwg-raster, "RaS2")
    ''' and Apple Raster (image/urf, "UNIRAST\0") page streams.
    ''' Used as a driverless fallback when Linux CUPS, macOS AirPrint, or Android clients
    ''' send raster data instead of PDF/JPEG.
    ''' </summary>
    Public NotInheritable Class PwgUrfDecoder

        Private Sub New()
        End Sub

        Public Shared Function IsPwgRaster(data As Byte()) As Boolean

            If data Is Nothing OrElse data.Length < 1800 Then Return False

            Return data(0) = &H52 AndAlso data(1) = &H61 AndAlso data(2) = &H53 AndAlso data(3) = &H32 ' "RaS2"

        End Function

        Public Shared Function IsAppleUrf(data As Byte()) As Boolean

            If data Is Nothing OrElse data.Length < 44 Then Return False

            Return data(0) = &H55 AndAlso data(1) = &H4E AndAlso data(2) = &H49 AndAlso data(3) = &H52 AndAlso
                   data(4) = &H41 AndAlso data(5) = &H53 AndAlso data(6) = &H54 AndAlso data(7) = 0 ' "UNIRAST\0"

        End Function

        Public Shared Function DecodePages(data As Byte(), isUrf As Boolean) As List(Of Bitmap)

            Dim pages As New List(Of Bitmap)()

            If data Is Nothing OrElse data.Length < 12 Then Return pages

            Dim pos As Integer = If(isUrf, 12, 4)
            Dim maxPages As Integer = 200

            While pages.Count < maxPages

                If isUrf Then

                    If pos + 32 > data.Length Then Exit While

                    Dim bpp As Integer = CInt(data(pos))
                    Dim colorSpace As Integer = CInt(data(pos + 1))
                    Dim width As Integer = ReadInt32BE(data, pos + 12)
                    Dim height As Integer = ReadInt32BE(data, pos + 16)
                    Dim dpi As Integer = ReadInt32BE(data, pos + 20)

                    pos += 32

                    If width <= 0 OrElse height <= 0 OrElse width > 20000 OrElse height > 28000 Then
                        Exit While
                    End If

                    Dim bytesPerPixel As Integer = Math.Max(1, bpp \ 8)
                    Dim bmp As Bitmap = DecodeRasterPage(data, pos, width, height, bytesPerPixel, colorSpace, dpi, dpi, True)

                    If bmp IsNot Nothing Then pages.Add(bmp)

                Else

                    If pos + 1796 > data.Length Then Exit While

                    Dim xDpi As Integer = ReadInt32BE(data, pos + 276)
                    Dim yDpi As Integer = ReadInt32BE(data, pos + 280)
                    Dim width As Integer = ReadInt32BE(data, pos + 372)
                    Dim height As Integer = ReadInt32BE(data, pos + 376)
                    Dim bitsPerPixel As Integer = ReadInt32BE(data, pos + 388)
                    Dim colorSpace As Integer = ReadInt32BE(data, pos + 400)

                    pos += 1796

                    If width <= 0 OrElse height <= 0 OrElse width > 20000 OrElse height > 28000 Then
                        Exit While
                    End If

                    Dim bytesPerPixel As Integer = Math.Max(1, bitsPerPixel \ 8)
                    Dim bmp As Bitmap = DecodeRasterPage(data, pos, width, height, bytesPerPixel, colorSpace, xDpi, yDpi, False)

                    If bmp IsNot Nothing Then pages.Add(bmp)

                End If

            End While

            Return pages

        End Function

        Private Shared Function DecodeRasterPage(data As Byte(), ByRef pos As Integer, width As Integer, height As Integer, bytesPerPixel As Integer, colorSpace As Integer, xDpi As Integer, yDpi As Integer, isUrf As Boolean) As Bitmap

            Dim bytesPerLine As Integer = width * bytesPerPixel
            Dim lineBuf(bytesPerLine - 1) As Byte
            Dim bmp As New Bitmap(width, height, PixelFormat.Format24bppRgb)

            If xDpi > 0 AndAlso yDpi > 0 Then
                Try
                    bmp.SetResolution(CSng(xDpi), CSng(yDpi))
                Catch
                End Try
            End If

            Dim rect As New Rectangle(0, 0, width, height)
            Dim bmpData As BitmapData = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb)

            Try

                Dim stride As Integer = bmpData.Stride
                Dim outRow(stride - 1) As Byte
                Dim y As Integer = 0

                While y < height AndAlso pos < data.Length

                    Dim lineRepeat As Integer = CInt(data(pos)) + 1

                    pos += 1

                    Dim lineOffset As Integer = 0

                    While lineOffset < bytesPerLine AndAlso pos < data.Length

                        Dim ctrl As Integer = CInt(data(pos))

                        pos += 1

                        If ctrl <= 127 Then

                            Dim count As Integer = ctrl + 1

                            If pos + bytesPerPixel > data.Length Then Exit While

                            Dim pIdx As Integer

                            For i As Integer = 0 To count - 1

                                If lineOffset + bytesPerPixel > bytesPerLine Then Exit For

                                For pIdx = 0 To bytesPerPixel - 1
                                    lineBuf(lineOffset + pIdx) = data(pos + pIdx)
                                Next

                                lineOffset += bytesPerPixel

                            Next

                            pos += bytesPerPixel

                        Else

                            Dim count As Integer = 257 - ctrl
                            Dim totalBytes As Integer = count * bytesPerPixel

                            If pos + totalBytes > data.Length Then
                                totalBytes = data.Length - pos
                            End If

                            Dim copyLen As Integer = Math.Min(totalBytes, bytesPerLine - lineOffset)

                            If copyLen > 0 Then
                                System.Buffer.BlockCopy(data, pos, lineBuf, lineOffset, copyLen)
                                lineOffset += copyLen
                            End If

                            pos += totalBytes

                        End If

                    End While

                    ' Convert decoded scanline to 24-bit BGR for Windows GDI Bitmap
                    ConvertScanlineToBgr(lineBuf, outRow, width, bytesPerPixel, colorSpace, isUrf)

                    Dim maxRepeat As Integer = Math.Min(lineRepeat, height - y)

                    For r As Integer = 0 To maxRepeat - 1

                        Dim rowPtr As IntPtr = New IntPtr(bmpData.Scan0.ToInt64() + CLng(y + r) * CLng(stride))

                        Marshal.Copy(outRow, 0, rowPtr, stride)

                    Next

                    y += maxRepeat

                End While

            Finally
                bmp.UnlockBits(bmpData)
            End Try

            Return bmp

        End Function

        Private Shared Sub ConvertScanlineToBgr(src As Byte(), dst As Byte(), width As Integer, bpp As Integer, colorSpace As Integer, isUrf As Boolean)

            For x As Integer = 0 To width - 1

                Dim di As Integer = x * 3
                Dim si As Integer = x * bpp

                If bpp = 1 Then

                    Dim v As Byte = src(si)

                    ' PWG K (colorSpace=3) is 0=white, 255=black -> invert
                    If Not isUrf AndAlso colorSpace = 3 Then
                        v = CByte(255 - CInt(v))
                    End If

                    dst(di) = v
                    dst(di + 1) = v
                    dst(di + 2) = v

                ElseIf bpp = 3 Then

                    ' Source is RGB, GDI Format24bppRgb expects BGR
                    dst(di) = src(si + 2)
                    dst(di + 1) = src(si + 1)
                    dst(di + 2) = src(si)

                ElseIf bpp >= 4 Then

                    ' CMYK or RGBA fallback
                    If (isUrf AndAlso colorSpace = 6) OrElse (Not isUrf AndAlso colorSpace = 6) Then

                        Dim c As Double = src(si) / 255.0
                        Dim m As Double = src(si + 1) / 255.0
                        Dim yk As Double = src(si + 2) / 255.0
                        Dim k As Double = src(si + 3) / 255.0

                        dst(di) = CByte(Math.Max(0, Math.Min(255, CInt((1.0 - yk) * (1.0 - k) * 255.0))))
                        dst(di + 1) = CByte(Math.Max(0, Math.Min(255, CInt((1.0 - m) * (1.0 - k) * 255.0))))
                        dst(di + 2) = CByte(Math.Max(0, Math.Min(255, CInt((1.0 - c) * (1.0 - k) * 255.0))))

                    Else
                        dst(di) = src(si + 2)
                        dst(di + 1) = src(si + 1)
                        dst(di + 2) = src(si)
                    End If

                End If
            Next

        End Sub

        Private Shared Function ReadInt32BE(buf As Byte(), offset As Integer) As Integer
            Return (CInt(buf(offset)) << 24) Or (CInt(buf(offset + 1)) << 16) Or (CInt(buf(offset + 2)) << 8) Or CInt(buf(offset + 3))
        End Function

    End Class

End Namespace
