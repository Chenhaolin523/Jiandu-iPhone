using System.Text;
using Foundation;
using Security;

// Optional storage for the WebDAV app password. The item stays on this device and is not in backups of other devices.
static class Vault
{
    const string Service="ReadBox.WebDAV";
    public static string Slot(string folder,string account)=>$"{account.Length}:{account}{folder.TrimEnd('/')}";
    static SecRecord Record(string slot)=>new(SecKind.GenericPassword) {Service=Service,Account=slot};
    public static string? Read(string slot)
    {
        using var query=Record(slot);
        using var found=SecKeyChain.QueryAsRecord(query,out var status);
        return status==SecStatusCode.Success && found?.ValueData is {} data ? Encoding.UTF8.GetString(data.ToArray()) : null;
    }
    public static bool Save(string slot,string secret)
    {
        if(!Remove(slot)) return false;
        using var item=Record(slot);
        item.ValueData=NSData.FromArray(Encoding.UTF8.GetBytes(secret));
        item.Accessible=SecAccessible.WhenUnlockedThisDeviceOnly;
        return SecKeyChain.Add(item)==SecStatusCode.Success;
    }
    public static bool Remove(string slot)
    {
        using var query=Record(slot);
        return SecKeyChain.Remove(query) is SecStatusCode.Success or SecStatusCode.ItemNotFound;
    }
}
