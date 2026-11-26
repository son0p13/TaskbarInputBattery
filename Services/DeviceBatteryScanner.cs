using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using TaskbarInputBattery.Models;
using static TaskbarInputBattery.Services.NativeMethods;

namespace TaskbarInputBattery.Services;

public sealed class DeviceBatteryScanner
{
    private static readonly Regex BtMacRegex = new(@"(?:DEV_|_DEV_VID&[0-9A-F]+_PID&[0-9A-F]+_REV&[0-9A-F]+_)([0-9A-F]{12})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VidPidRegex = new(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] AudioOrPhoneExclusions =
    [
        "hands-free", "headset", "headphone", "earbud", "airpods", "soundbar",
        "speaker", "audio", "avrcp", "a2dp", "fiil", "moondrop", "galaxy", "iphone", "pixel"
    ];

    private sealed class PnpNode
    {
        public required string InstanceId { get; init; }
        public required string ClassName { get; init; }
        public required string DisplayName { get; init; }
        public Guid ContainerId { get; init; }
        public byte? BtBattery { get; init; }
        public bool? IsConnected { get; init; }
        public string? BtMac { get; init; }
    }

    private sealed class HidEndpoint
    {
        public required string DevicePath { get; init; }
        public required string InstanceId { get; init; }
        public Guid ContainerId { get; init; }
        public ushort VendorId { get; init; }
        public ushort ProductId { get; init; }
        public ushort UsagePage { get; init; }
        public ushort Usage { get; init; }
        public ushort InputLen { get; init; }
        public ushort OutputLen { get; init; }
        public ushort FeatureLen { get; init; }
        public string ProductName { get; init; } = string.Empty;
        public string Manufacturer { get; init; } = string.Empty;
    }

    public ScanSnapshot Scan(bool hideWiredUsb = false)
    {
        var pnpNodes = EnumeratePnpNodes();
        var hidEndpoints = EnumerateHidEndpoints();

        var candidates = new List<InputDeviceReading>();

        // 1. Scan Razer wireless/wired battery-capable peripherals (VID 0x1532)
        ScanVendor1532Devices(hidEndpoints, candidates);

        // 2. Scan Logitech 2.4GHz / Lightspeed wireless peripherals (VID 0x046D)
        ScanVendor046DDevices(hidEndpoints, pnpNodes, candidates);

        // 3. Scan standard HID Battery Strength / Power Device descriptors (0x06/0x20, 0x84, 0x85)
        ScanStandardHidBatteryDevices(hidEndpoints, pnpNodes, candidates);

        // 3. Scan Bluetooth Classic & BLE keyboard/mouse battery properties
        ScanBluetoothDevices(pnpNodes, hidEndpoints, candidates);

        // 4. Scan active external USB wired keyboards & mice as fallback
        if (!hideWiredUsb)
        {
            ScanWiredUsbFallbacks(hidEndpoints, pnpNodes, candidates);
        }

        // Deduplicate by DeviceKey, preferring connected + battery-bearing entries
        var deduped = candidates
            .GroupBy(c => c.DeviceKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderByDescending(x => x.IsConnected)
                .ThenByDescending(x => x.HasBattery)
                .ThenByDescending(x => x.IsCharging)
                .First())
            .ToList();

        var bestKeyboard = PickBestForCategory(deduped, InputCategory.Keyboard);
        var bestMouse = PickBestForCategory(deduped, InputCategory.Mouse);

        return new ScanSnapshot
        {
            Keyboard = bestKeyboard,
            Mouse = bestMouse,
            AllDetected = deduped
                .OrderByDescending(d => d.IsConnected)
                .ThenBy(d => d.Category)
                .ThenByDescending(d => d.HasBattery)
                .ToList(),
            Timestamp = DateTime.Now
        };
    }

    private static InputDeviceReading? PickBestForCategory(List<InputDeviceReading> list, InputCategory category)
    {
        return list
            .Where(d => d.Category == category && d.IsConnected)
            .OrderByDescending(d => d.HasBattery)
            .ThenByDescending(d => d.IsCharging)
            .FirstOrDefault();
    }

    private static void ScanVendor1532Devices(List<HidEndpoint> endpoints, List<InputDeviceReading> output)
    {
        // Filter to primary control interfaces (FeatureLen == 91 on MI_00)
        var controlEndpoints = endpoints
            .Where(e => e.VendorId == 0x1532 && e.FeatureLen == 91)
            .ToList();

        if (controlEndpoints.Count == 0)
            return;

        // Check whether any sibling endpoint is a wireless receiver so we know when a wired PID means charging
        bool hasReceiverSibling = controlEndpoints.Any(e =>
            e.ProductName.Contains("Receiver", StringComparison.OrdinalIgnoreCase) ||
            e.ProductName.Contains("Dongle", StringComparison.OrdinalIgnoreCase));

        foreach (var ep in controlEndpoints)
        {
            // Determine whether this device family is primarily a Mouse or a Keyboard via MI_00 usage
            var category = ep.UsagePage == 0x0001 && ep.Usage == 0x0002
                ? InputCategory.Mouse
                : InputCategory.Keyboard;

            if (TryQueryVendor1532Battery(ep.DevicePath, out int percent, out bool flagCharging))
            {
                bool isReceiver = ep.ProductName.Contains("Receiver", StringComparison.OrdinalIgnoreCase) ||
                                  ep.ProductName.Contains("Dongle", StringComparison.OrdinalIgnoreCase);

                bool charging = flagCharging || (!isReceiver && hasReceiverSibling);
                string cleanName = CleanProductName(ep.ProductName, category == InputCategory.Mouse ? "Wireless Mouse" : "Wireless Keyboard");
                string transport = isReceiver ? "2.4GHz Wireless" : (charging ? "USB Charging" : "USB / Wireless");

                // Group receiver + wired cable of the same model under one logical key
                string baseModelKey = $"1532:{cleanName.Replace(" Receiver", "", StringComparison.OrdinalIgnoreCase).Trim()}";

                output.Add(new InputDeviceReading
                {
                    Category = category,
                    Name = cleanName.Replace(" Receiver", "", StringComparison.OrdinalIgnoreCase).Trim(),
                    Transport = transport,
                    DeviceKey = baseModelKey,
                    BatteryPercent = percent,
                    IsCharging = charging,
                    IsConnected = true
                });
            }
        }
    }

    private static bool TryQueryVendor1532Battery(string devicePath, out int batteryPercent, out bool isCharging)
    {
        batteryPercent = 0;
        isCharging = false;

        using var handle = CreateFileW(devicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return false;

        byte[] txCandidates = [0x3F, 0x1F, 0xFF];
        foreach (byte txId in txCandidates)
        {
            if (SendVendor1532Control(handle, txId, 0x07, 0x80, out byte[] resp) && resp[1] == 0x02)
            {
                byte rawLevel = resp[10];
                // When a wireless dongle has its mouse powered off or on cable, rawLevel is 0
                if (rawLevel == 0)
                    continue;

                batteryPercent = Math.Clamp((int)Math.Round(rawLevel * 100.0 / 255.0), 1, 100);

                if (SendVendor1532Control(handle, txId, 0x07, 0x81, out byte[] chgResp) && chgResp[1] == 0x02)
                {
                    isCharging = chgResp[10] == 0x01;
                }
                return true;
            }
        }

        return false;
    }

    private static bool SendVendor1532Control(SafeFileHandle handle, byte transactionId, byte cmdClass, byte cmdId, out byte[] response)
    {
        response = new byte[91];
        byte[] request = new byte[91];
        request[0] = 0x00; // HID Report ID
        request[1] = 0x00; // New command status
        request[2] = transactionId;
        request[6] = 0x02; // Payload length
        request[7] = cmdClass;
        request[8] = cmdId;

        byte checksum = 0;
        for (int i = 3; i <= 88; i++)
            checksum ^= request[i];
        request[89] = checksum;

        if (!HidD_SetFeature(handle, request, request.Length))
            return false;

        Thread.Sleep(30);

        response[0] = 0x00;
        return HidD_GetFeature(handle, response, response.Length);
    }

    private static void ScanVendor046DDevices(
        List<HidEndpoint> endpoints,
        List<PnpNode> pnpNodes,
        List<InputDeviceReading> output)
    {
        var vendorLongEndpoints = endpoints
            .Where(e => e.VendorId == 0x046D && e.UsagePage >= 0xFF00 && e.OutputLen == 20 && e.InputLen == 20)
            .ToList();

        foreach (var ep in vendorLongEndpoints)
        {
            using var handle = CreateFileW(
                ep.DevicePath,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);

            if (handle.IsInvalid)
                continue;

            byte[] devIndices = [0xFF, 0x01, 0x02];
            foreach (byte devIdx in devIndices)
            {
                if (TryQueryVendor046DBattery(handle, devIdx, out int pct, out bool charging))
                {
                    var cat = InferCategoryFromContainer(ep.ContainerId, ep.VendorId, ep.ProductId, endpoints, pnpNodes)
                              ?? InputCategory.Mouse;
                    string name = ResolveFriendlyContainerName(ep, pnpNodes, cat);

                    output.Add(new InputDeviceReading
                    {
                        Category = cat,
                        Name = name,
                        Transport = "2.4GHz Lightspeed",
                        DeviceKey = $"046D:{ep.ProductId:X4}:{devIdx}",
                        BatteryPercent = pct,
                        IsCharging = charging,
                        IsConnected = true
                    });
                    break;
                }
            }
        }
    }

    private static bool TryQueryVendor046DBattery(SafeFileHandle handle, byte devIdx, out int percent, out bool charging)
    {
        percent = 0;
        charging = false;

        // Look up feature 0x1004 (Unified Battery) via root feature 0x0000
        if (ExchangeOverlapped20(handle, devIdx, 0x00, 0x00, 0x10, 0x04, out byte[] rootResp) && rootResp[4] != 0)
        {
            byte featIdx = rootResp[4];
            if (ExchangeOverlapped20(handle, devIdx, featIdx, 0x10, 0x00, 0x00, out byte[] batResp) && batResp[4] is > 0 and <= 100)
            {
                percent = batResp[4];
                charging = batResp[6] is 1 or 2 or 3;
                return true;
            }
        }

        // Fallback to feature 0x1000 (Battery Status)
        if (ExchangeOverlapped20(handle, devIdx, 0x00, 0x00, 0x10, 0x00, out byte[] legRoot) && legRoot[4] != 0)
        {
            byte featIdx = legRoot[4];
            if (ExchangeOverlapped20(handle, devIdx, featIdx, 0x00, 0x00, 0x00, out byte[] legBat) && legBat[4] is > 0 and <= 100)
            {
                percent = legBat[4];
                charging = legBat[6] is >= 1 and <= 4;
                return true;
            }
        }

        return false;
    }

    private static bool ExchangeOverlapped20(
        SafeFileHandle handle,
        byte devIdx,
        byte featureIndex,
        byte funcAndSwId,
        byte arg0,
        byte arg1,
        out byte[] response)
    {
        response = new byte[20];
        byte[] request = new byte[20];
        request[0] = 0x11;
        request[1] = devIdx;
        request[2] = featureIndex;
        request[3] = (byte)((funcAndSwId & 0xF0) | 0x0A);
        request[4] = arg0;
        request[5] = arg1;

        using var writeEvt = new ManualResetEvent(false);
        IntPtr wOvMem = Marshal.AllocHGlobal(Marshal.SizeOf<NATIVE_OVERLAPPED>());
        try
        {
            var writeOv = new NATIVE_OVERLAPPED { EventHandle = writeEvt.SafeWaitHandle.DangerousGetHandle() };
            Marshal.StructureToPtr(writeOv, wOvMem, false);
            bool wOk = WriteFile(handle, request, request.Length, out _, wOvMem);
            if (!wOk)
            {
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING)
                    return false;

                if (WaitForSingleObject(writeOv.EventHandle, 50) != 0)
                {
                    var cancelWrite = Marshal.PtrToStructure<NATIVE_OVERLAPPED>(wOvMem);
                    CancelIoEx(handle, ref cancelWrite);
                    return false;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(wOvMem);
        }

        // Read up to 3 packets within 60ms budget to skip unrelated mouse/notification reports
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var readEvt = new ManualResetEvent(false);
            IntPtr ovMem = Marshal.AllocHGlobal(Marshal.SizeOf<NATIVE_OVERLAPPED>());
            try
            {
                var readOv = new NATIVE_OVERLAPPED { EventHandle = readEvt.SafeWaitHandle.DangerousGetHandle() };
                Marshal.StructureToPtr(readOv, ovMem, false);

                bool rOk = ReadFile(handle, response, response.Length, out int readBytes, ovMem);
                if (!rOk)
                {
                    if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING)
                        return false;

                    if (WaitForSingleObject(readOv.EventHandle, 50) != 0)
                    {
                        var cancelOv = Marshal.PtrToStructure<NATIVE_OVERLAPPED>(ovMem);
                        CancelIoEx(handle, ref cancelOv);
                        return false;
                    }

                    var doneOv = Marshal.PtrToStructure<NATIVE_OVERLAPPED>(ovMem);
                    if (!GetOverlappedResult(handle, ref doneOv, out readBytes, false) || readBytes < 7)
                        return false;
                }

                if (response[1] == devIdx && response[2] == featureIndex && (response[3] & 0x0F) == 0x0A)
                    return true;
            }
            finally
            {
                Marshal.FreeHGlobal(ovMem);
            }
        }

        return false;
    }

    private static void ScanStandardHidBatteryDevices(
        List<HidEndpoint> endpoints,
        List<PnpNode> pnpNodes,
        List<InputDeviceReading> output)
    {
        foreach (var ep in endpoints)
        {
            if (ep.VendorId == 0x1532)
                continue; // Handled above

            using var handle = CreateFileW(ep.DevicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                continue;

            if (!HidD_GetPreparsedData(handle, out IntPtr preparsed) || preparsed == IntPtr.Zero)
                continue;

            try
            {
                if (HidP_GetCaps(preparsed, out var caps) != HIDP_STATUS_SUCCESS)
                    continue;

                if (TryReadHidBatteryValue(handle, preparsed, HIDP_REPORT_TYPE.HidP_Feature, caps.NumberFeatureValueCaps, caps.FeatureReportByteLength, out int pct) ||
                    TryReadHidBatteryValue(handle, preparsed, HIDP_REPORT_TYPE.HidP_Input, caps.NumberInputValueCaps, caps.InputReportByteLength, out pct))
                {
                    var category = InferCategoryFromContainer(ep.ContainerId, ep.VendorId, ep.ProductId, endpoints, pnpNodes);
                    if (category is null)
                        continue;

                    string name = ResolveFriendlyContainerName(ep, pnpNodes, category.Value);
                    output.Add(new InputDeviceReading
                    {
                        Category = category.Value,
                        Name = name,
                        Transport = ep.DevicePath.Contains("00001812", StringComparison.OrdinalIgnoreCase) ? "Bluetooth LE" : "Wireless HID",
                        DeviceKey = ep.ContainerId != Guid.Empty ? $"CNT:{ep.ContainerId}" : $"HID:{ep.InstanceId}",
                        BatteryPercent = pct,
                        IsCharging = false,
                        IsConnected = true
                    });
                }
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }
    }

    private static bool TryReadHidBatteryValue(
        SafeFileHandle handle,
        IntPtr preparsed,
        HIDP_REPORT_TYPE reportType,
        ushort valueCapsCount,
        ushort reportLength,
        out int percent)
    {
        percent = 0;
        if (valueCapsCount == 0 || reportLength == 0)
            return false;

        ushort len = valueCapsCount;
        var valueCaps = new HIDP_VALUE_CAPS[len];
        if (HidP_GetValueCaps(reportType, valueCaps, ref len, preparsed) != HIDP_STATUS_SUCCESS)
            return false;

        for (int i = 0; i < len; i++)
        {
            var vc = valueCaps[i];
            ushort usage = vc.UsageMin;

            bool isBatteryStrength = vc.UsagePage == 0x0006 && usage == 0x0020;
            bool isPowerCapacity = (vc.UsagePage == 0x0084 || vc.UsagePage == 0x0085) && (usage == 0x0065 || usage == 0x0066);
            if (!isBatteryStrength && !isPowerCapacity)
                continue;

            byte[] report = new byte[reportLength];
            report[0] = vc.ReportID;

            bool readOk = reportType == HIDP_REPORT_TYPE.HidP_Feature
                ? HidD_GetFeature(handle, report, report.Length)
                : HidD_GetInputReport(handle, report, report.Length);

            if (!readOk)
                continue;

            if (HidP_GetUsageValue(reportType, vc.UsagePage, vc.LinkCollection, usage, out uint rawVal, preparsed, report, (uint)report.Length) == HIDP_STATUS_SUCCESS)
            {
                int max = vc.LogicalMax > vc.LogicalMin ? vc.LogicalMax : 100;
                int min = vc.LogicalMin >= 0 ? vc.LogicalMin : 0;
                if (max > min)
                {
                    int scaled = (int)Math.Round((rawVal - min) * 100.0 / (max - min));
                    if (scaled is > 0 and <= 100)
                    {
                        percent = scaled;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static void ScanBluetoothDevices(
        List<PnpNode> pnpNodes,
        List<HidEndpoint> endpoints,
        List<InputDeviceReading> output)
    {
        var btBatteryNodes = pnpNodes.Where(n => n.BtBattery.HasValue).ToList();
        foreach (var node in btBatteryNodes)
        {
            string lowerName = node.DisplayName.ToLowerInvariant();
            if (AudioOrPhoneExclusions.Any(ex => lowerName.Contains(ex, StringComparison.Ordinal)))
                continue;

            if (node.InstanceId.Contains("0000111E", StringComparison.OrdinalIgnoreCase) ||
                node.InstanceId.Contains("0000110B", StringComparison.OrdinalIgnoreCase))
            {
                // Hands-Free / Audio Sink Bluetooth service GUIDs
                continue;
            }

            InputCategory? category = InferBluetoothCategory(node, pnpNodes, endpoints);
            if (category is null)
                continue;

            // Verify actual live connection status so cached disconnected BLE devices don't masquerade as active
            bool connected = node.IsConnected ?? false;
            if (!connected && node.ContainerId != Guid.Empty)
            {
                connected = pnpNodes.Any(sibling =>
                    sibling.ContainerId == node.ContainerId &&
                    sibling.IsConnected == true);
            }

            output.Add(new InputDeviceReading
            {
                Category = category.Value,
                Name = node.DisplayName,
                Transport = node.InstanceId.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase) ? "Bluetooth LE" : "Bluetooth",
                DeviceKey = node.ContainerId != Guid.Empty ? $"CNT:{node.ContainerId}" : $"BT:{node.BtMac ?? node.InstanceId}",
                BatteryPercent = Math.Clamp((int)node.BtBattery!.Value, 0, 100),
                IsCharging = false,
                IsConnected = connected
            });
        }
    }

    private static InputCategory? InferBluetoothCategory(PnpNode node, List<PnpNode> allNodes, List<HidEndpoint> endpoints)
    {
        // 1. Check HID endpoints in the same ContainerId or sharing the same Bluetooth MAC
        var matchingEndpoints = endpoints.Where(e =>
            (node.ContainerId != Guid.Empty && e.ContainerId == node.ContainerId) ||
            (!string.IsNullOrEmpty(node.BtMac) && e.DevicePath.Contains(node.BtMac, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        bool hasMouse = matchingEndpoints.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0002);
        bool hasKeyboard = matchingEndpoints.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0006);

        if (hasMouse && !hasKeyboard) return InputCategory.Mouse;
        if (hasKeyboard && !hasMouse) return InputCategory.Keyboard;

        // 2. Check sibling PnP classes in the same container
        if (node.ContainerId != Guid.Empty)
        {
            var classes = allNodes
                .Where(n => n.ContainerId == node.ContainerId)
                .Select(n => n.ClassName)
                .ToList();

            if (classes.Any(c => c.Equals("Mouse", StringComparison.OrdinalIgnoreCase)) &&
                !classes.Any(c => c.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)))
                return InputCategory.Mouse;

            if (classes.Any(c => c.Equals("Keyboard", StringComparison.OrdinalIgnoreCase)))
                return InputCategory.Keyboard;
        }

        // 3. Name heuristics for known Bluetooth keyboards & mice (including disconnected paired ones)
        string n = node.DisplayName;
        if (Regex.IsMatch(n, @"\b(mouse|mx master|mx anywhere|orochi|basilisk|deathadder|viper|superlight|trackball|m\d{3})\b", RegexOptions.IgnoreCase))
            return InputCategory.Mouse;

        if (Regex.IsMatch(n, @"(\bkb\b|-kb\b|keyboard|keychron|nuphy|hhkb|anne pro|rk\d+|akko|aula|k\d{2,3})", RegexOptions.IgnoreCase))
            return InputCategory.Keyboard;

        if (hasMouse) return InputCategory.Mouse;
        if (hasKeyboard) return InputCategory.Keyboard;

        return null;
    }

    private static void ScanWiredUsbFallbacks(
        List<HidEndpoint> endpoints,
        List<PnpNode> pnpNodes,
        List<InputDeviceReading> output)
    {
        // Group external USB HID endpoints by ContainerId (or VID:PID if container missing)
        var externalGroups = endpoints
            .Where(ep => !IsInternalOrVirtualDevice(ep.InstanceId, ep.DevicePath))
            .Where(ep => ep.UsagePage == 0x0001 && (ep.Usage == 0x0002 || ep.Usage == 0x0006))
            .GroupBy(ep => ep.ContainerId != Guid.Empty ? $"CNT:{ep.ContainerId}" : $"VP:{ep.VendorId:X4}:{ep.ProductId:X4}");

        foreach (var group in externalGroups)
        {
            var items = group.ToList();
            var sample = items[0];

            // Skip if we already found a battery-reporting device for this container or Razer family
            if (sample.VendorId == 0x1532 && output.Any(o => o.DeviceKey.StartsWith("1532:", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (output.Any(o => o.DeviceKey.Equals(group.Key, StringComparison.OrdinalIgnoreCase) && o.IsConnected))
                continue;

            // Determine primary category: check MI_00 first so mice with macro keyboard interfaces stay Mice
            var mi00 = items.FirstOrDefault(i => i.InstanceId.Contains("MI_00", StringComparison.OrdinalIgnoreCase)) ?? sample;
            InputCategory category;
            if (mi00.Usage == 0x0002)
                category = InputCategory.Mouse;
            else if (mi00.Usage == 0x0006)
                category = InputCategory.Keyboard;
            else if (items.Any(i => i.Usage == 0x0002) && !items.Any(i => i.InstanceId.Contains("MI_00") && i.Usage == 0x0006))
                category = InputCategory.Mouse;
            else
                category = InputCategory.Keyboard;

            string friendly = ResolveFriendlyContainerName(mi00, pnpNodes, category);

            output.Add(new InputDeviceReading
            {
                Category = category,
                Name = friendly,
                Transport = "USB Wired",
                DeviceKey = group.Key,
                BatteryPercent = null,
                IsCharging = false,
                IsConnected = true
            });
        }
    }

    private static bool IsInternalOrVirtualDevice(string instanceId, string devicePath)
    {
        string s = $"{instanceId} {devicePath}";
        return s.Contains("ACPI\\", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("PNP0C50", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("ACPI0011", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("MSNB", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("MSI0007", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("RZVIRTUAL", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase);
    }

    private static InputCategory? InferCategoryFromContainer(
        Guid containerId,
        ushort vid,
        ushort pid,
        List<HidEndpoint> endpoints,
        List<PnpNode> pnpNodes)
    {
        var related = endpoints.Where(e =>
            (containerId != Guid.Empty && e.ContainerId == containerId) ||
            (vid != 0 && e.VendorId == vid && e.ProductId == pid)).ToList();

        var mi00 = related.FirstOrDefault(e => e.InstanceId.Contains("MI_00", StringComparison.OrdinalIgnoreCase));
        if (mi00 is not null)
        {
            if (mi00.UsagePage == 0x0001 && mi00.Usage == 0x0002) return InputCategory.Mouse;
            if (mi00.UsagePage == 0x0001 && mi00.Usage == 0x0006) return InputCategory.Keyboard;
        }

        if (related.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0002))
            return InputCategory.Mouse;
        if (related.Any(e => e.UsagePage == 0x0001 && e.Usage == 0x0006))
            return InputCategory.Keyboard;

        return null;
    }

    private static string ResolveFriendlyContainerName(HidEndpoint ep, List<PnpNode> pnpNodes, InputCategory fallbackCategory)
    {
        string prod = ep.ProductName.Trim();
        string mfg = ep.Manufacturer.Trim();

        if (!string.IsNullOrWhiteSpace(prod) &&
            !prod.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase) &&
            !prod.StartsWith("HID-compliant", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(mfg) &&
                !prod.Contains(mfg, StringComparison.OrdinalIgnoreCase) &&
                !mfg.Equals("(Standard system devices)", StringComparison.OrdinalIgnoreCase))
            {
                return $"{mfg} {prod}".Trim();
            }
            return prod;
        }

        if (ep.ContainerId != Guid.Empty)
        {
            var containerName = pnpNodes
                .Where(n => n.ContainerId == ep.ContainerId)
                .Select(n => n.DisplayName)
                .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n) &&
                                     !n.Equals("USB Composite Device", StringComparison.OrdinalIgnoreCase) &&
                                     !n.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase) &&
                                     !n.StartsWith("HID ", StringComparison.OrdinalIgnoreCase) &&
                                     !n.StartsWith("HID-", StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrWhiteSpace(containerName))
                return containerName;
        }

        return fallbackCategory == InputCategory.Keyboard ? "External Keyboard" : "External Mouse";
    }

    private static string CleanProductName(string raw, string fallback) =>
        string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();

    private static List<PnpNode> EnumeratePnpNodes()
    {
        var result = new List<PnpNode>();
        IntPtr devSet = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (devSet == IntPtr.Zero || devSet == new IntPtr(-1))
            return result;

        try
        {
            var devInfo = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var idBuf = new StringBuilder(512);
            int index = 0;

            while (SetupDiEnumDeviceInfo(devSet, index++, ref devInfo))
            {
                idBuf.Clear();
                if (!SetupDiGetDeviceInstanceIdW(devSet, ref devInfo, idBuf, idBuf.Capacity, out _))
                    continue;

                string instanceId = idBuf.ToString();
                string className = ReadStringProperty(devSet, ref devInfo, DEVPKEY_Device_Class) ?? string.Empty;
                string? friendly = ReadStringProperty(devSet, ref devInfo, DEVPKEY_Device_FriendlyName)
                                   ?? ReadStringProperty(devSet, ref devInfo, DEVPKEY_Device_BusReportedDeviceDesc)
                                   ?? ReadStringProperty(devSet, ref devInfo, DEVPKEY_Device_DeviceDesc);

                Guid containerId = ReadGuidProperty(devSet, ref devInfo, DEVPKEY_Device_ContainerId);
                byte? btBat = ReadByteProperty(devSet, ref devInfo, DEVPKEY_Bluetooth_Battery);
                bool? isConn = ReadBoolProperty(devSet, ref devInfo, DEVPKEY_Device_IsConnected);

                string? btMac = null;
                var macMatch = BtMacRegex.Match(instanceId);
                if (macMatch.Success)
                    btMac = macMatch.Groups[1].Value.ToUpperInvariant();

                result.Add(new PnpNode
                {
                    InstanceId = instanceId,
                    ClassName = className,
                    DisplayName = friendly ?? instanceId,
                    ContainerId = containerId,
                    BtBattery = btBat,
                    IsConnected = isConn,
                    BtMac = btMac
                });
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devSet);
        }

        return result;
    }

    private static List<HidEndpoint> EnumerateHidEndpoints()
    {
        var list = new List<HidEndpoint>();
        HidD_GetHidGuid(out Guid hidGuid);

        IntPtr devSet = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devSet == IntPtr.Zero || devSet == new IntPtr(-1))
            return list;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            int index = 0;

            while (SetupDiEnumDeviceInterfaces(devSet, IntPtr.Zero, ref hidGuid, index++, ref ifData))
            {
                var devInfo = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                SetupDiGetDeviceInterfaceDetailW(devSet, ref ifData, IntPtr.Zero, 0, out int requiredSize, ref devInfo);
                if (requiredSize <= 0)
                    continue;

                IntPtr detailBuffer = Marshal.AllocHGlobal(requiredSize);
                try
                {
                    // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W: 8 on x64, 6 on x86
                    Marshal.WriteInt32(detailBuffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devSet, ref ifData, detailBuffer, requiredSize, out _, ref devInfo))
                        continue;

                    string devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailBuffer, 4)) ?? string.Empty;
                    if (string.IsNullOrEmpty(devicePath))
                        continue;

                    var idSb = new StringBuilder(512);
                    SetupDiGetDeviceInstanceIdW(devSet, ref devInfo, idSb, idSb.Capacity, out _);
                    string instanceId = idSb.ToString();
                    Guid containerId = ReadGuidProperty(devSet, ref devInfo, DEVPKEY_Device_ContainerId);

                    ushort vid = 0, pid = 0, up = 0, u = 0, inLen = 0, outLen = 0, featLen = 0;
                    string prodStr = string.Empty, mfgStr = string.Empty;

                    var vpMatch = VidPidRegex.Match(instanceId);
                    if (vpMatch.Success)
                    {
                        ushort.TryParse(vpMatch.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out vid);
                        ushort.TryParse(vpMatch.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, null, out pid);
                    }

                    using var h = CreateFileW(devicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (!h.IsInvalid)
                    {
                        var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (HidD_GetAttributes(h, ref attr))
                        {
                            vid = attr.VendorID;
                            pid = attr.ProductID;
                        }

                        var sbProd = new StringBuilder(256);
                        if (HidD_GetProductString(h, sbProd, sbProd.Capacity))
                            prodStr = sbProd.ToString();

                        var sbMfg = new StringBuilder(256);
                        if (HidD_GetManufacturerString(h, sbMfg, sbMfg.Capacity))
                            mfgStr = sbMfg.ToString();

                        if (HidD_GetPreparsedData(h, out IntPtr pp) && pp != IntPtr.Zero)
                        {
                            if (HidP_GetCaps(pp, out var caps) == HIDP_STATUS_SUCCESS)
                            {
                                up = caps.UsagePage;
                                u = caps.Usage;
                                inLen = caps.InputReportByteLength;
                                outLen = caps.OutputReportByteLength;
                                featLen = caps.FeatureReportByteLength;
                            }
                            HidD_FreePreparsedData(pp);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(prodStr))
                    {
                        prodStr = ReadStringProperty(devSet, ref devInfo, DEVPKEY_Device_BusReportedDeviceDesc) ?? string.Empty;
                    }

                    list.Add(new HidEndpoint
                    {
                        DevicePath = devicePath,
                        InstanceId = instanceId,
                        ContainerId = containerId,
                        VendorId = vid,
                        ProductId = pid,
                        UsagePage = up,
                        Usage = u,
                        InputLen = inLen,
                        OutputLen = outLen,
                        FeatureLen = featLen,
                        ProductName = prodStr,
                        Manufacturer = mfgStr
                    });
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuffer);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devSet);
        }

        return list;
    }

    private static string? ReadStringProperty(IntPtr devSet, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY key)
    {
        SetupDiGetDevicePropertyW(devSet, ref devInfo, ref key, out uint propType, null, 0, out int reqSize, 0);
        if (reqSize <= 2 || propType != DEVPROP_TYPE_STRING)
            return null;

        byte[] buf = new byte[reqSize];
        if (!SetupDiGetDevicePropertyW(devSet, ref devInfo, ref key, out _, buf, buf.Length, out _, 0))
            return null;

        return Encoding.Unicode.GetString(buf).TrimEnd('\0');
    }

    private static byte? ReadByteProperty(IntPtr devSet, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY key)
    {
        byte[] buf = new byte[4];
        if (!SetupDiGetDevicePropertyW(devSet, ref devInfo, ref key, out uint propType, buf, buf.Length, out int reqSize, 0))
            return null;

        if (propType == DEVPROP_TYPE_BYTE && reqSize >= 1)
            return buf[0];
        if (propType == DEVPROP_TYPE_UINT32 && reqSize >= 4)
            return (byte)Math.Clamp(BitConverter.ToUInt32(buf, 0), 0, 100);

        return null;
    }

    private static bool? ReadBoolProperty(IntPtr devSet, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY key)
    {
        byte[] buf = new byte[4];
        if (!SetupDiGetDevicePropertyW(devSet, ref devInfo, ref key, out uint propType, buf, buf.Length, out int reqSize, 0))
            return null;

        if (propType == DEVPROP_TYPE_BOOLEAN && reqSize >= 1)
            return buf[0] != 0;

        return null;
    }

    private static Guid ReadGuidProperty(IntPtr devSet, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY key)
    {
        byte[] buf = new byte[16];
        if (!SetupDiGetDevicePropertyW(devSet, ref devInfo, ref key, out uint propType, buf, buf.Length, out int reqSize, 0))
            return Guid.Empty;

        return propType == DEVPROP_TYPE_GUID && reqSize == 16 ? new Guid(buf) : Guid.Empty;
    }
}
