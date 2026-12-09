using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// The provisioned Store packages, which Windows installs for every account (with Windows or a feature update), from
/// <c>PackageManager.FindProvisionedPackages</c> (Windows 10 2004+, administrator only). Their programs are allowed when no
/// rule decides them (<see cref="KidsCtrl.Shared.DecisionLevel.Windows"/>). It is called through WinRT's documented ABI,
/// so the agent needs no Windows SDK projection.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe class WindowsPackages
{
    const string PackageManagerClass = "Windows.Management.Deployment.PackageManager";
    static readonly Guid IidPackageManager9 = new("1aa79035-cc71-4b2e-80a6-c7041d8579a7");

    // Slots after IUnknown (3) and IInspectable (3).
    const int FindProvisionedPackagesSlot = 6;   // IPackageManager9
    const int VectorGetAtSlot = 6, VectorSizeSlot = 7;   // IVector<T>
    const int PackageIdSlot = 6;                 // IPackage.Id (the default interface of Package)
    const int FamilyNameSlot = 13;               // IPackageId: Name, Version, Architecture, ResourceId, Publisher, PublisherId, FullName, FamilyName

    /// <summary>Family names. Throws when Windows cannot list them.</summary>
    public static List<string> Provisioned()
    {
        int init = RoInitialize(1); // RO_INIT_MULTITHREADED; S_FALSE (already initialized) still needs RoUninitialize
        IntPtr className = IntPtr.Zero, inspectable = IntPtr.Zero, manager = IntPtr.Zero, vector = IntPtr.Zero;
        try
        {
            Check(WindowsCreateString(PackageManagerClass, PackageManagerClass.Length, out className), "WindowsCreateString");
            Check(RoActivateInstance(className, out inspectable), "activating PackageManager");
            var iid = IidPackageManager9;
            Check(Marshal.QueryInterface(inspectable, in iid, out manager), "IPackageManager9 (Windows 10 2004 or later)");
            Check(((delegate* unmanaged<IntPtr, IntPtr*, int>)Slot(manager, FindProvisionedPackagesSlot))(manager, &vector), "FindProvisionedPackages");
            uint count;
            Check(((delegate* unmanaged<IntPtr, uint*, int>)Slot(vector, VectorSizeSlot))(vector, &count), "IVector.Size");
            var names = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IntPtr package = IntPtr.Zero, id = IntPtr.Zero, family = IntPtr.Zero;
                try
                {
                    if (((delegate* unmanaged<IntPtr, uint, IntPtr*, int>)Slot(vector, VectorGetAtSlot))(vector, i, &package) < 0 || package == IntPtr.Zero) continue;
                    if (((delegate* unmanaged<IntPtr, IntPtr*, int>)Slot(package, PackageIdSlot))(package, &id) < 0 || id == IntPtr.Zero) continue;
                    if (((delegate* unmanaged<IntPtr, IntPtr*, int>)Slot(id, FamilyNameSlot))(id, &family) < 0) continue;
                    if (Text(family) is { Length: > 0 } name) names.Add(name);
                }
                finally
                {
                    if (family != IntPtr.Zero) WindowsDeleteString(family);
                    if (id != IntPtr.Zero) Marshal.Release(id);
                    if (package != IntPtr.Zero) Marshal.Release(package);
                }
            }
            return names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        finally
        {
            if (vector != IntPtr.Zero) Marshal.Release(vector);
            if (manager != IntPtr.Zero) Marshal.Release(manager);
            if (inspectable != IntPtr.Zero) Marshal.Release(inspectable);
            if (className != IntPtr.Zero) WindowsDeleteString(className);
            if (init >= 0) RoUninitialize();
        }
    }

    static IntPtr Slot(IntPtr comObject, int slot) => (*(IntPtr**)comObject)[slot];

    static string? Text(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return null;
        var chars = WindowsGetStringRawBuffer(hstring, out var length);
        return chars == IntPtr.Zero ? null : new string((char*)chars, 0, (int)length);
    }

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed: 0x{hr:X8}");
    }

    [DllImport("combase.dll")] static extern int RoInitialize(int initType);
    [DllImport("combase.dll")] static extern void RoUninitialize();
    [DllImport("combase.dll")] static extern int RoActivateInstance(IntPtr activatableClassId, out IntPtr instance);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
