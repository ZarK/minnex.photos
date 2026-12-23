using Minnex.Photos.Sidecar;

/// <summary>
/// Tool outputs for the evidence mapping tests, as exiftool (-json -a -G1 -n) and ffprobe print
/// them. They were read from public corpus files or from files written for these tests; the
/// values carry no personal data.
/// </summary>
internal static partial class MetadataToolFieldMapperTests
{
  // A phone JPEG: sub-second capture date with offset, GPS in the southern and western
  // hemispheres below sea level, lens and camera settings, and a thumbnail IFD.
  private const string PhoneJpegExiftool = """
          {
            "SourceFile": "C:/Users/owner/Pictures/2021/IMG_0412.JPG",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "IMG_0412.JPG",
            "System:Directory": "C:/Users/owner/Pictures/2021",
            "System:FileSize": 31267,
            "File:FileType": "JPEG",
            "File:FileTypeExtension": "JPG",
            "File:MIMEType": "image/jpeg",
            "File:ExifByteOrder": "MM",
            "File:ImageWidth": 320,
            "File:ImageHeight": 240,
            "File:EncodingProcess": 0,
            "File:BitsPerSample": 8,
            "File:ColorComponents": 3,
            "File:YCbCrSubSampling": "1 1",
            "IFD0:Make": "Apple",
            "IFD0:Model": "iPhone 12 Pro",
            "IFD0:Orientation": 6,
            "IFD0:Software": 14.6,
            "IFD0:ModifyDate": "2021:07:04 18:05:09",
            "IFD0:YCbCrPositioning": 1,
            "ExifIFD:ExposureTime": 0.008333333333,
            "ExifIFD:FNumber": 1.6,
            "ExifIFD:ISO": 64,
            "ExifIFD:ExifVersion": "0232",
            "ExifIFD:DateTimeOriginal": "2021:07:04 18:05:09",
            "ExifIFD:CreateDate": "2021:07:04 18:05:09",
            "ExifIFD:OffsetTime": "-05:00",
            "ExifIFD:OffsetTimeOriginal": "-05:00",
            "ExifIFD:ComponentsConfiguration": "1 2 3 0",
            "ExifIFD:Flash": 25,
            "ExifIFD:FocalLength": 4.2,
            "ExifIFD:SubSecTimeOriginal": 412,
            "ExifIFD:SubSecTimeDigitized": 412,
            "ExifIFD:ColorSpace": 65535,
            "ExifIFD:ExifImageWidth": 4032,
            "ExifIFD:ExifImageHeight": 3024,
            "ExifIFD:FocalLengthIn35mmFormat": 26,
            "ExifIFD:LensMake": "Apple",
            "ExifIFD:LensModel": "iPhone 12 Pro back triple camera 4.2mm f/1.6",
            "GPS:GPSVersionID": "2 3 0 0",
            "GPS:GPSLatitudeRef": "S",
            "GPS:GPSLatitude": 12.0464,
            "GPS:GPSLongitudeRef": "W",
            "GPS:GPSLongitude": 77.0428,
            "GPS:GPSAltitudeRef": 1,
            "GPS:GPSAltitude": 4.2,
            "IFD1:Compression": 6,
            "IFD1:Orientation": 6,
            "IFD1:XResolution": 72,
            "IFD1:YResolution": 72,
            "IFD1:ResolutionUnit": 2,
            "IFD1:ThumbnailOffset": 786,
            "IFD1:ThumbnailLength": 15241,
            "IFD1:ThumbnailImage": "(Binary data 15241 bytes, use -b option to extract)",
            "Composite:Aperture": 1.6,
            "Composite:ImageSize": "320 240",
            "Composite:Megapixels": 0.0768,
            "Composite:ScaleFactor35efl": 6.19047619047619,
            "Composite:ShutterSpeed": 0.008333333333,
            "Composite:SubSecCreateDate": "2021:07:04 18:05:09.412",
            "Composite:SubSecDateTimeOriginal": "2021:07:04 18:05:09.412-05:00",
            "Composite:SubSecModifyDate": "2021:07:04 18:05:09-05:00",
            "Composite:GPSAltitude": -4.2,
            "Composite:GPSLatitude": -12.0464,
            "Composite:GPSLongitude": -77.0428,
            "Composite:CircleOfConfusion": "0.00485362671697076",
            "Composite:FOV": 69.3903656740024,
            "Composite:FocalLength35efl": 26,
            "Composite:GPSPosition": "-12.0464 -77.0428",
            "Composite:HyperfocalDistance": 2.27149730354231,
            "Composite:LightValue": 8.90689059566623,
            "Composite:LensID": "iPhone 12 Pro back triple camera 4.2mm f/1.6"
          }
          """;

  // A phone HEIC with maker notes, an ICC profile and GPS.
  private const string PhoneHeicExiftool = """
          {
            "SourceFile": "C:/Users/owner/Pictures/2021/IMG_2208.HEIC",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "IMG_2208.HEIC",
            "System:Directory": "C:/Users/owner/Pictures/2021",
            "System:FileSize": 1843312,
            "File:FileType": "HEIC",
            "File:FileTypeExtension": "HEIC",
            "File:MIMEType": "image/heic",
            "File:ExifByteOrder": "MM",
            "File:ImageWidth": 4032,
            "File:ImageHeight": 3024,
            "QuickTime:MajorBrand": "heic",
            "QuickTime:MinorVersion": "0.0.0",
            "QuickTime:CompatibleBrands": ["mif1","MiHE","MiPr","miaf","MiHB","heic"],
            "QuickTime:HandlerType": "pict",
            "QuickTime:ImageSpatialExtent": "4032 3024",
            "QuickTime:Rotation": 90,
            "Meta:PrimaryItemReference": 49,
            "XMP-x:XMPToolkit": "XMP Core 6.0.0",
            "XMP-HDRGainMap:HDRGainMapVersion": 65536,
            "IFD0:Make": "Apple",
            "IFD0:Model": "iPhone 13",
            "IFD0:Orientation": 6,
            "IFD0:XResolution": 72,
            "IFD0:YResolution": 72,
            "IFD0:ResolutionUnit": 2,
            "IFD0:Software": "16.1.1",
            "IFD0:ModifyDate": "2022:12:03 11:47:21",
            "IFD0:HostComputer": "iPhone 13",
            "ExifIFD:ExposureTime": 0.00043233895373973,
            "ExifIFD:FNumber": 1.6,
            "ExifIFD:ExposureProgram": 2,
            "ExifIFD:ISO": 50,
            "ExifIFD:ExifVersion": "0232",
            "ExifIFD:DateTimeOriginal": "2022:12:03 11:47:21",
            "ExifIFD:CreateDate": "2022:12:03 11:47:21",
            "ExifIFD:OffsetTime": "+01:00",
            "ExifIFD:OffsetTimeOriginal": "+01:00",
            "ExifIFD:OffsetTimeDigitized": "+01:00",
            "ExifIFD:Flash": 16,
            "ExifIFD:FocalLength": 5.1,
            "ExifIFD:SubSecTimeOriginal": 655,
            "ExifIFD:SubSecTimeDigitized": 655,
            "ExifIFD:ColorSpace": 65535,
            "ExifIFD:ExifImageWidth": 4032,
            "ExifIFD:ExifImageHeight": 3024,
            "ExifIFD:FocalLengthIn35mmFormat": 26,
            "ExifIFD:LensInfo": "1.539999962 5.1 1.6 2.4",
            "ExifIFD:LensMake": "Apple",
            "ExifIFD:LensModel": "iPhone 13 back dual wide camera 5.1mm f/1.6",
            "ExifIFD:CompositeImage": 2,
            "Apple:MakerNoteVersion": 14,
            "Apple:HDRHeadroom": 1.01,
            "Apple:HDRGain": 0.0027,
            "ICC-header:ProfileCMMType": "appl",
            "ICC-header:ColorSpaceData": "RGB ",
            "ICC-header:ProfileConnectionSpace": "XYZ ",
            "ICC_Profile:ProfileDescription": "Display P3",
            "GPS:GPSLatitudeRef": "N",
            "GPS:GPSLatitude": 59.9127,
            "GPS:GPSLongitudeRef": "E",
            "GPS:GPSLongitude": 10.7461,
            "GPS:GPSAltitudeRef": 0,
            "GPS:GPSAltitude": 23.5,
            "Composite:Aperture": 1.6,
            "Composite:ImageSize": "4032 3024",
            "Composite:Megapixels": 12.192768,
            "Composite:ShutterSpeed": 0.00043233895373973,
            "Composite:SubSecCreateDate": "2022:12:03 11:47:21.655+01:00",
            "Composite:SubSecDateTimeOriginal": "2022:12:03 11:47:21.655+01:00",
            "Composite:SubSecModifyDate": "2022:12:03 11:47:21+01:00",
            "Composite:GPSAltitude": 23.5,
            "Composite:GPSLatitude": 59.9127,
            "Composite:GPSLongitude": 10.7461,
            "Composite:LensID": "iPhone 13 back dual wide camera 5.1mm f/1.6"
          }
          """;

  // A Nikon NEF (public raw sample): the capture date also in IFD0, and a 160 px IFD0 image
  // beside the full-size SubIFD image.
  private const string NefExiftool = """
          {
            "SourceFile": "D:/raw/D2H_3957.NEF",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "D2H_3957.NEF",
            "System:Directory": "D:/raw",
            "System:FileSize": 3236017,
            "File:FileType": "NEF",
            "File:FileTypeExtension": "NEF",
            "File:MIMEType": "image/x-nikon-nef",
            "File:ExifByteOrder": "MM",
            "IFD0:SubfileType": 1,
            "IFD0:ImageWidth": 160,
            "IFD0:ImageHeight": 120,
            "IFD0:BitsPerSample": "8 8 8",
            "IFD0:Compression": 1,
            "IFD0:Make": "NIKON CORPORATION",
            "IFD0:Model": "NIKON D2H",
            "IFD0:Orientation": 1,
            "IFD0:Software": "Ver.2.01",
            "IFD0:ModifyDate": "2005:09:24 13:23:28",
            "IFD0:DateTimeOriginal": "2005:09:24 13:23:28",
            "IFD0:ThumbnailTIFF": "(Binary data 57816 bytes, use -b option to extract)",
            "SubIFD:SubfileType": 0,
            "SubIFD:ImageWidth": 2496,
            "SubIFD:ImageHeight": 1648,
            "SubIFD:BitsPerSample": 12,
            "SubIFD:Compression": 34713,
            "ExifIFD:ExposureTime": 0.002,
            "ExifIFD:FNumber": 8,
            "ExifIFD:ExposureProgram": 3,
            "ExifIFD:ISO": 200,
            "ExifIFD:DateTimeOriginal": "2005:09:24 13:23:28",
            "ExifIFD:CreateDate": "2005:09:24 13:23:28",
            "ExifIFD:Flash": 0,
            "ExifIFD:FocalLength": 28,
            "ExifIFD:SubSecTimeOriginal": 21,
            "ExifIFD:FocalLengthIn35mmFormat": 42,
            "Nikon:ISO": "0 200",
            "Nikon:LensType": 1,
            "PreviewIFD:Compression": 6,
            "PreviewIFD:PreviewImageStart": 8256,
            "PreviewIFD:PreviewImageLength": 108601,
            "Composite:Aperture": 8,
            "Composite:ImageSize": "2496 1648",
            "Composite:ShutterSpeed": 0.002,
            "Composite:SubSecDateTimeOriginal": "2005:09:24 13:23:28.21",
            "Composite:FocalLength35efl": 42,
            "Composite:PreviewImage": "(Binary data 108601 bytes, use -b option to extract)"
          }
          """;

  // A Canon CRW (public raw sample): date, make and model only in the CanonRaw group, and the
  // ISO only as a computed value.
  private const string CrwExiftool = """
          {
            "SourceFile": "D:/raw/CRW_1693.CRW",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "CRW_1693.CRW",
            "System:Directory": "D:/raw",
            "System:FileSize": 2300702,
            "File:FileType": "CRW",
            "File:FileTypeExtension": "CRW",
            "File:MIMEType": "image/x-canon-crw",
            "CanonRaw:JpgFromRaw": "(Binary data 37780 bytes, use -b option to extract)",
            "CanonRaw:ImageWidth": 2048,
            "CanonRaw:ImageHeight": 1536,
            "CanonRaw:Rotation": 0,
            "CanonRaw:DateTimeOriginal": "2003:10:08 06:22:52",
            "CanonRaw:TimeZoneCode": 0,
            "CanonRaw:OriginalFileName": "CRW_1693.CRW",
            "CanonRaw:Make": "Canon",
            "CanonRaw:Model": "Canon PowerShot G1",
            "CanonRaw:BaseISO": 100,
            "Canon:FocalLength": 14.59375,
            "Canon:AutoISO": 100,
            "Canon:BaseISO": 50,
            "Canon:FNumber": 2.35279398330056,
            "Canon:ExposureTime": 0.028656376350146,
            "Canon:CameraISO": "Auto",
            "Canon:LensType": 65535,
            "Composite:ISO": 50,
            "Composite:Aperture": 2.35279398330056,
            "Composite:ImageSize": "2048 1536",
            "Composite:ShutterSpeed": 0.028656376350146,
            "Composite:FocalLength35efl": 78.917906151185
          }
          """;

  // A film scan (TIFF) whose capture date, lens and camera settings are in its embedded XMP.
  private const string ScanTiffExiftool = """
          {
            "SourceFile": "D:/scans/1998/summer cabin.tif",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "summer cabin.tif",
            "System:Directory": "D:/scans/1998",
            "System:FileSize": 13504,
            "File:FileType": "TIFF",
            "File:FileTypeExtension": "TIF",
            "File:MIMEType": "image/tiff",
            "File:ExifByteOrder": "MM",
            "IFD0:ImageWidth": 70,
            "IFD0:ImageHeight": 46,
            "IFD0:BitsPerSample": "8 8 8",
            "IFD0:Compression": 1,
            "IFD0:PhotometricInterpretation": 2,
            "IFD0:DocumentName": "input_truecolor.tmp",
            "IFD0:Orientation": 1,
            "IFD0:SamplesPerPixel": 3,
            "IFD0:ResolutionUnit": 1,
            "XMP-x:XMPToolkit": "Image::ExifTool 13.59",
            "XMP-aux:Lens": "EF 50mm f/1.8 II",
            "XMP-dc:Title": "Summer cabin",
            "XMP-exif:DateTimeOriginal": "1998:08:14 16:20:00",
            "XMP-exif:ExposureTime": 0.004,
            "XMP-exif:FNumber": 1.8,
            "XMP-exif:FlashFired": false,
            "XMP-exif:FocalLength": 50,
            "XMP-exif:ISO": 400,
            "XMP-tiff:Make": "Nikon",
            "XMP-tiff:Model": "Super Coolscan 5000 ED",
            "Composite:Aperture": 1.8,
            "Composite:ImageSize": "70 46",
            "Composite:ShutterSpeed": 0.004,
            "Composite:Flash": 0,
            "Composite:FocalLength35efl": 50,
            "Composite:LensID": "EF 50mm f/1.8 II"
          }
          """;

  // An iPhone-style MOV: the capture date with its offset in the Keys group, the UTC movie date,
  // make and model, and GPS coordinates.
  private const string PhoneMovExiftool = """
          {
            "SourceFile": "C:/Users/owner/Pictures/2021/IMG_0413.MOV",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "IMG_0413.MOV",
            "System:Directory": "C:/Users/owner/Pictures/2021",
            "System:FileSize": 2632373,
            "File:FileType": "MOV",
            "File:FileTypeExtension": "MOV",
            "File:MIMEType": "video/quicktime",
            "QuickTime:MajorBrand": "qt  ",
            "QuickTime:MinorVersion": "0.2.0",
            "QuickTime:CompatibleBrands": ["qt  "],
            "QuickTime:MovieHeaderVersion": 0,
            "QuickTime:CreateDate": "2019:06:15 12:32:00",
            "QuickTime:ModifyDate": "2019:06:15 12:32:10",
            "QuickTime:TimeScale": 1000,
            "QuickTime:Duration": 81.584,
            "QuickTime:HandlerType": "mdta",
            "Track1:TrackCreateDate": "2019:06:15 12:32:00",
            "Track1:TrackDuration": 81.584,
            "Track1:ImageWidth": 640,
            "Track1:ImageHeight": 360,
            "Track1:CompressorID": "avc1",
            "Track1:VideoFrameRate": 24,
            "UserData:SoftwareVersion": "Lavf62.12.101",
            "Keys:CreationDate": "2019:06:15 14:32:00+02:00",
            "Keys:Make": "Apple",
            "Keys:Model": "iPhone 12",
            "Keys:Software": 14.6,
            "Keys:GPSCoordinates": "59.9127 10.7461 12.3",
            "Composite:ImageSize": "640 360",
            "Composite:Megapixels": 0.2304,
            "Composite:AvgBitrate": 257225,
            "Composite:Rotation": 0,
            "Composite:GPSAltitude": 12.3,
            "Composite:GPSAltitudeRef": 0,
            "Composite:GPSLatitude": 59.9127,
            "Composite:GPSLongitude": 10.7461,
            "Composite:GPSPosition": "59.9127 10.7461"
          }
          """;

  private const string PhoneMovFfprobe = """
          {"streams": [{"index": 0, "codec_name": "h264", "codec_long_name": "H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10", "profile": "Constrained Baseline", "codec_type": "video", "width": 640, "height": 360, "pix_fmt": "yuv420p", "chroma_location": "left", "r_frame_rate": "24/1", "avg_frame_rate": "24/1", "time_base": "1/12288", "duration": "81.541667", "bit_rate": "257358", "nb_frames": "1957", "tags": {"handler_name": "VideoHandler", "vendor_id": "FFMP", "encoder": "Lavc62.28.101 libx264"}}], "format": {"filename": "C:/Users/owner/Pictures/2021/IMG_0413.MOV", "nb_streams": 1, "nb_programs": 0, "nb_stream_groups": 0, "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "format_long_name": "QuickTime / MOV", "start_time": "0.041016", "duration": "81.541667", "size": "2632373", "bit_rate": "258260", "probe_score": 100}}
          """;

  // An AVI (public action clip) with a RIFF capture date added.
  private const string AviExiftool = """
          {
            "SourceFile": "D:/video/brush_hair_0.avi",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "brush_hair_0.avi",
            "System:Directory": "D:/video",
            "System:FileSize": 838656,
            "File:FileType": "AVI",
            "File:FileTypeExtension": "AVI",
            "File:MIMEType": "video/x-msvideo",
            "File:BMPVersion": 40,
            "File:ImageWidth": 320,
            "File:ImageHeight": 240,
            "File:BitDepth": 24,
            "File:Compression": "DX50",
            "RIFF:FrameRate": 30.000300003,
            "RIFF:FrameCount": 409,
            "RIFF:StreamCount": 1,
            "RIFF:ImageWidth": 320,
            "RIFF:ImageHeight": 240,
            "RIFF:StreamType": "vids",
            "RIFF:VideoFrameRate": 30.000000003,
            "RIFF:DateTimeOriginal": "2007:04:09 10:11:12",
            "Composite:ImageSize": "320 240",
            "Composite:Megapixels": 0.0768,
            "Composite:Duration": 13.633197
          }
          """;

  private const string AviFfprobe = """
          {"streams": [{"index": 0, "codec_name": "mpeg4", "codec_long_name": "MPEG-4 part 2", "codec_type": "video", "width": 320, "height": 240, "coded_width": 320, "coded_height": 240, "has_b_frames": 1, "sample_aspect_ratio": "1:1", "display_aspect_ratio": "4:3", "pix_fmt": "yuv420p", "level": -99, "chroma_location": "left", "r_frame_rate": "30/1", "avg_frame_rate": "30/1", "time_base": "1/30", "start_pts": 0, "start_time": "0.000000", "duration_ts": 409, "duration": "13.633333", "bit_rate": "486036", "nb_frames": "409"}], "format": {"filename": "D:/video/brush_hair_0.avi", "nb_streams": 1, "nb_programs": 0, "nb_stream_groups": 0, "format_name": "avi", "format_long_name": "AVI (Audio Video Interleaved)", "start_time": "0.000000", "duration": "13.633333", "size": "838656", "bit_rate": "492120", "probe_score": 100}}
          """;

  // The media file of the sidecar sample, with an exiftool warning of its own.
  private const string SidecarMediaJpegExiftool = """
          {
            "SourceFile": "D:/Takeout/Photos from 2019/IMG_4521.JPG",
            "ExifTool:ExifToolVersion": 13.59,
            "ExifTool:Warning": "[minor] Unrecognized MakerNotes",
            "System:FileName": "IMG_4521.JPG",
            "System:Directory": "D:/Takeout/Photos from 2019",
            "System:FileSize": 204811,
            "File:FileType": "JPEG",
            "File:FileTypeExtension": "JPG",
            "File:MIMEType": "image/jpeg",
            "File:ImageWidth": 1076,
            "File:ImageHeight": 773,
            "IFD0:Make": "Canon",
            "IFD0:Model": "Canon EOS 5D Mark IV",
            "ExifIFD:DateTimeOriginal": "2019:06:15 14:32:00"
          }
          """;

  // An XMP sidecar in the full-file-name form (IMG_4521.JPG.xmp).
  private const string FullFormXmpExiftool = """
          {
            "SourceFile": "D:/Takeout/Photos from 2019/IMG_4521.JPG.xmp",
            "ExifTool:ExifToolVersion": 13.59,
            "System:FileName": "IMG_4521.JPG.xmp",
            "System:Directory": "D:/Takeout/Photos from 2019",
            "System:FileSize": 1760,
            "File:FileType": "XMP",
            "File:FileTypeExtension": "XMP",
            "File:MIMEType": "application/rdf+xml",
            "XMP-x:XMPToolkit": "Image::ExifTool 13.59",
            "XMP-dc:Description": "Family trip to the coast",
            "XMP-dc:Subject": ["family","beach","summer"],
            "XMP-dc:Title": "Beach day",
            "XMP-exif:GPSAltitude": 35,
            "XMP-exif:GPSAltitudeRef": 0,
            "XMP-exif:GPSLatitude": 59.9127,
            "XMP-exif:GPSLongitude": -10.7461,
            "XMP-exifEX:LensModel": "EF24-105mm f/4L IS USM",
            "XMP-photoshop:DateCreated": "2019:06:15 14:32:00+02:00",
            "XMP-tiff:Make": "Canon",
            "XMP-tiff:Model": "Canon EOS 5D Mark IV",
            "XMP-xmp:CreateDate": "2019:06:15 14:32:00",
            "XMP-xmp:ModifyDate": "2023:02:01 09:00:00+01:00",
            "XMP-xmp:Rating": 4,
            "Composite:GPSAltitude": 35,
            "Composite:GPSLatitudeRef": "N",
            "Composite:GPSLongitudeRef": "W",
            "Composite:GPSPosition": "59.9127 -10.7461",
            "Composite:LensID": "EF24-105mm f/4L IS USM"
          }
          """;

  // An older XMP sidecar in the same-stem form (IMG_4521.xmp) with a warning.
  private const string SameStemXmpExiftool = """
          {
            "SourceFile": "D:/Takeout/Photos from 2019/IMG_4521.xmp",
            "ExifTool:ExifToolVersion": 13.59,
            "ExifTool:Warning": "XMP format error (no closing tag for unclosed-tag)",
            "System:FileName": "IMG_4521.xmp",
            "System:Directory": "D:/Takeout/Photos from 2019",
            "System:FileSize": 512,
            "File:FileType": "XMP",
            "File:FileTypeExtension": "XMP",
            "File:MIMEType": "application/rdf+xml",
            "XMP-x:XMPToolkit": "XMP Core 4.4.0",
            "XMP-dc:Title": "Beach",
            "XMP-exif:FlashFired": "True",
            "XMP-xmp:CreateDate": "2019:06:15 14:32:00"
          }
          """;

  private const string TakeoutJson = """
          {"title":"IMG_4521.JPG","description":"Beach day","imageViews":"3","creationTime":{"timestamp":"1560700000","formatted":"16 Jun 2019, 15:46:40 UTC"},"photoTakenTime":{"timestamp":"1560609120","formatted":"15 Jun 2019, 14:32:00 UTC"},"geoData":{"latitude":59.9127,"longitude":10.7461,"altitude":12.3,"latitudeSpan":0.0,"longitudeSpan":0.0},"geoDataExif":{"latitude":59.9127,"longitude":10.7461,"altitude":12.3,"latitudeSpan":0.0,"longitudeSpan":0.0},"people":[{"name":"Kari"}],"url":"https://photos.google.com/photo/AF1QipExample","googlePhotosOrigin":{"mobileUpload":{"deviceType":"ANDROID_PHONE"}}}
          """;

  // An Apple XML plist whose keys use mixed case.
  private const string ApplePlistXml = """
          <?xml version="1.0" encoding="UTF-8"?>
          <plist version="1.0">
          <dict>
            <key>CaptureDate</key><date>2019-06-15T12:32:00Z</date>
            <key>Latitude</key><real>59.9127</real>
            <key>Longitude</key><real>10.7461</real>
            <key>Orientation</key><integer>1</integer>
            <key>adjustmentData</key>
            <dict>
              <key>AdjustmentEditorBundleID</key><string>com.apple.Photos</string>
            </dict>
          </dict>
          </plist>
          """;

  // A PNG (public sample) in a day folder whose file name starts with a time.
  private const string FolderTimePngExiftool = """
          {
            "SourceFile": "D:/images/italy/2007/08/03/152300_img1234.png",
            "ExifTool:ExifToolVersion": 13.59,
            "ExifTool:Warning": "[minor] Text/EXIF chunk(s) found after PNG IDAT (may be ignored by some readers) [x4]",
            "File:FileType": "PNG",
            "File:FileTypeExtension": "PNG",
            "File:MIMEType": "image/png",
            "PNG:ImageWidth": 1076,
            "PNG:ImageHeight": 773,
            "PNG:BitDepth": 8,
            "PNG:ColorType": 2,
            "PNG:Compression": 0,
            "PNG:Filter": 0,
            "PNG:Interlace": 0,
            "PNG:Datecreate": "2010-12-25T20:47:01-05:00",
            "PNG-pHYs:PixelsPerUnitX": 7874,
            "PNG-pHYs:PixelsPerUnitY": 7874,
            "Composite:ImageSize": "1076 773",
            "Composite:Megapixels": 0.831748
          }
          """;

  // A news JPEG (public sample) whose only capture date is the IPTC date and time created; exiftool
  // joins them as Composite:DateTimeCreated and, without a DateTimeOriginal, as Composite:DateTimeOriginal.
  private const string IptcJpegExiftool = """
          {
            "SourceFile": "C:/photos/000000404249.jpg",
            "ExifTool:ExifToolVersion": 13.59,
            "ExifTool:Warning": "Non-standard header for APP1 XMP segment",
            "File:FileType": "JPEG",
            "File:FileTypeExtension": "JPG",
            "File:MIMEType": "image/jpeg",
            "File:ImageWidth": 427,
            "File:ImageHeight": 640,
            "IPTC:ApplicationRecordVersion": 2,
            "IPTC:DateCreated": "2011:03:19",
            "IPTC:TimeCreated": "11:44:54",
            "XMP-x:XMPToolkit": "XMP Core 4.4.0",
            "XMP-xmp:Rating": 5,
            "Composite:ImageSize": "427 640",
            "Composite:Megapixels": 0.27328,
            "Composite:DateTimeCreated": "2011:03:19 11:44:54",
            "Composite:DateTimeOriginal": "2011:03:19 11:44:54"
          }
          """;

  // A FlashPix image (public sample): its only date is the creation date of its property set.
  private const string FlashPixExiftool = """
          {
            "SourceFile": "C:/photos/input_truecolor.fpx",
            "ExifTool:ExifToolVersion": 13.59,
            "File:FileType": "FPX",
            "File:FileTypeExtension": "FPX",
            "File:MIMEType": "image/vnd.fpx",
            "FlashPix:CodePage": 1252,
            "FlashPix:LastPrinted": "2003:02:19 01:49:08",
            "FlashPix:CreateDate": "2003:02:19 01:49:08",
            "FlashPix:ModifyDate": "2003:02:19 01:49:08",
            "FlashPix:ImageWidth": 70,
            "FlashPix:ImageHeight": 46
          }
          """;
}
