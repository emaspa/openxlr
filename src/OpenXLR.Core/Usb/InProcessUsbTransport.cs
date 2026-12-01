namespace OpenXLR.Core;

/// <summary>
/// libusb in this process. The helper process runs on it; the daemon only
/// does when asked to (see <see cref="UsbTransport.Create"/>). A transfer
/// that never returns leaves its thread parked in libusb and the handle
/// abandoned, which is exactly what the helper process exists to contain.
/// </summary>
public sealed class InProcessUsbTransport : IUsbTransport
{
    private IntPtr _ctx;
    private IntPtr _handle;

    public bool IsOpen => _handle != IntPtr.Zero;

    private readonly UsbLocation? _location;
    public InProcessUsbTransport(UsbLocation? location = null) => _location = location;
    public bool Open(ushort vendorId, ushort productId) => OpenAt(vendorId, productId, _location);
    public bool Open(ushort vendorId, ushort productId, byte bus, byte address)
        => OpenAt(vendorId, productId, new UsbLocation(bus, address, "", null));
    private bool OpenAt(ushort vendorId, ushort productId, UsbLocation? location)
    {
        if (_ctx == IntPtr.Zero)
        {
            int rc = LibUsb.libusb_init(out _ctx);
            if (rc != 0) throw new InvalidOperationException($"libusb_init failed: {LibUsb.StrError(rc)}");
        }
        Close();
        _handle = location is null ? LibUsb.libusb_open_device_with_vid_pid(_ctx, vendorId, productId)
            : LibUsb.OpenAt(_ctx, vendorId, productId, location.Bus, location.Address);
        if (_handle == IntPtr.Zero) return false;
        _claimed = ClaimedInterface(vendorId, productId);
        if (_claimed < 0) return true;
        int claim = LibUsb.libusb_claim_interface(_handle, _claimed);
        if (claim != 0)
        {
            LibUsb.libusb_close(_handle);
            _handle = IntPtr.Zero;
            // No logger here, and the helper's loop must not see an exception:
            // say why on stderr (the daemon forwards the helper's to its log,
            // and in the daemon itself it is the journal) and report the
            // device as not opened.
            Console.Error.WriteLine($"usb: claiming interface {_claimed} failed: {LibUsb.StrError(claim)}");
            _claimed = -1;
            return false;
        }
        return true;
    }

    // The interface claimed by the open device, -1 for none.
    private int _claimed = -1;

    /// <summary>
    /// The interface an open claims for this model, or -1 for none. Every
    /// model has its vendor interface claimed (<see cref="LibUsb.VendorInterface"/>)
    /// but the Wave Neo, which has none: its interface 3 is HID and bound by
    /// usbhid, so a claim fails with LIBUSB_ERROR_BUSY. Its requests go to
    /// the device recipient, which usbfs sends without a claim.
    /// </summary>
    internal static int ClaimedInterface(ushort vendorId, ushort productId)
        => vendorId == Devices.WaveNeoDevice.VendorId && productId == Devices.WaveNeoDevice.ProductId ? -1 : LibUsb.VendorInterface;

    public void Close()
    {
        if (_handle != IntPtr.Zero)
        {
            if (_claimed >= 0) LibUsb.libusb_release_interface(_handle, _claimed);
            LibUsb.libusb_close(_handle);
            _handle = IntPtr.Zero;
            _claimed = -1;
        }
    }

    public int ControlTransfer(byte bmRequestType, byte bRequest, ushort wValue, ushort wIndex,
        byte[] data, ushort wLength, uint timeoutMs)
    {
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("USB device not open");
        try
        {
            return LibUsb.ControlTransfer(_handle, bmRequestType, bRequest, wValue, wIndex, data, wLength, timeoutMs);
        }
        catch (UsbHungException)
        {
            _handle = IntPtr.Zero;   // never closed: the stuck native call may still touch it
            throw;
        }
    }

    /// <summary>How long a reset may take before it counts as stuck; libusb has no timeout of its own for it.</summary>
    private const uint ResetTimeoutMs = 5000;

    public int Reset()
    {
        if (_handle == IntPtr.Zero) throw new InvalidOperationException("USB device not open");
        IntPtr handle = _handle;
        try
        {
            return LibUsb.Guarded(() => LibUsb.libusb_reset_device(handle), ResetTimeoutMs, "libusb_reset_device");
        }
        catch (UsbHungException)
        {
            _handle = IntPtr.Zero;   // never closed: the stuck native call may still touch it
            throw;
        }
    }

    public void Dispose()
    {
        Close();
        if (_ctx != IntPtr.Zero) { LibUsb.libusb_exit(_ctx); _ctx = IntPtr.Zero; }
    }
}
