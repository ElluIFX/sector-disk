param([long[]]$Records = @(81885, 15))

$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class MftInspector {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr CreateFile(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(IntPtr handle,uint control,byte[] input,uint inputSize,byte[] output,uint outputSize,out uint returned,IntPtr overlap);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    public static string Inspect(long requested) {
        IntPtr handle=CreateFile(@"\\.\C:",0x80000000,7,IntPtr.Zero,3,0,IntPtr.Zero);
        if(handle==new IntPtr(-1)) return "Open failed: "+Marshal.GetLastWin32Error();
        byte[] output=new byte[65552]; uint returned;
        bool success=DeviceIoControl(handle,0x00090068,BitConverter.GetBytes(requested),8,output,(uint)output.Length,out returned,IntPtr.Zero);
        int error=Marshal.GetLastWin32Error(); CloseHandle(handle);
        if(!success) return "Record "+requested+" failed: "+error;
        int start=12; int length=(int)BitConverter.ToUInt32(output,8);
        StringBuilder text=new StringBuilder();
        text.AppendLine("Requested="+requested+" Actual="+BitConverter.ToUInt64(output,0)+" Length="+length+" Returned="+returned);
        text.AppendLine("Header="+BitConverter.ToString(output,start,48));
        int usa=BitConverter.ToUInt16(output,start+4), count=BitConverter.ToUInt16(output,start+6);
        text.AppendLine("USA="+usa+" Count="+count+" Words="+BitConverter.ToString(output,start+usa,Math.Min(count*2,64)));
        for(int i=1;i<count && i<16;i++) {
            int stride=length/(count-1); int tail=start+i*stride-2;
            text.AppendLine("Tail"+i+"="+BitConverter.ToUInt16(output,tail).ToString("X4")+" Saved="+BitConverter.ToUInt16(output,start+usa+i*2).ToString("X4"));
        }
        int offset=BitConverter.ToUInt16(output,start+20),used=(int)BitConverter.ToUInt32(output,start+24);
        for(int i=0;offset+24<used && i<32;i++) {
            uint type=BitConverter.ToUInt32(output,start+offset), size=BitConverter.ToUInt32(output,start+offset+4);
            if(type==0xffffffff || size<24 || offset+size>length) break;
            byte form=output[start+offset+8];
            string line="Attribute="+type.ToString("X")+" Offset="+offset+" Size="+size+" Form="+form;
            if(form==1 && size>=64) line+=" Lowest="+BitConverter.ToUInt64(output,start+offset+16)+" Highest="+BitConverter.ToUInt64(output,start+offset+24)+" Map="+BitConverter.ToUInt16(output,start+offset+32);
            text.AppendLine(line); offset+=(int)size;
        }
        return text.ToString();
    }
}
'@
foreach ($record in $Records) { [MftInspector]::Inspect($record) }
