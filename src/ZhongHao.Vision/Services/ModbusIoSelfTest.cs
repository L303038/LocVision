using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;

namespace ZhongHao.Vision.Services;

// Local device emulator. No camera, external controller or field network is accessed.
internal static class ModbusIoSelfTest
{
    internal static async Task<(bool, string)> Verify()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var points = new List<IoPoint> {
            new("输出0",IoArea.Coil,0,0,true),new("只读线圈",IoArea.Coil,1),new("输入",IoArea.Discrete,65535),
            new("信号",IoArea.Holding,120,3,true),new("邻位",IoArea.Holding,120,15),new("寄存输入",IoArea.Input,160,0),
            new("保持整字",IoArea.Holding,120,Writable:true,Whole:true), new("输入整字",IoArea.Input,160,Whole:true) };
        var map = new ModbusMap { Host="127.0.0.1", Port=((IPEndPoint)listener.LocalEndpoint).Port, Unit=7, Points=points };
        void Test(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); }
        ushort word = 0xA552, coil = 2;
        var requests = new List<byte>();
        int errorMode = 0;
        static ushort Read(byte[] bytes, int index) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(index));
        static void Put(byte[] bytes, int index, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(index), value);
        async Task Serve()
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            socket.NoDelay = true;
            var stream = socket.GetStream();
            bool written = false;
            while (!token.IsCancellationRequested)
            {
                byte[] header = new byte[7];
                try { await stream.ReadExactlyAsync(header, token); }
                catch (EndOfStreamException) { return; }
                Test(header[6] == 7 && Read(header,2) == 0, "MBAP");
                byte[] pdu = new byte[Read(header,4)-1];
                await stream.ReadExactlyAsync(pdu,token);
                byte f = pdu[0]; requests.Add(f);
                int addr = Read(pdu,1), count = Read(pdu,3);
                byte[] response;
                switch (f)
                {
                    case 1: Test(addr == 0 && count is 1 or 2, "线圈地址"); response = [1,1,(byte)coil]; break;
                    case 2: Test(addr == 65535 && count == 1, "输入地址"); response = [2,1,1]; break;
                    case 3: Test(addr == 120 && count == 1, "共用字读取"); response = [3,2,(byte)(word >> 8),(byte)word]; break;
                    case 4: Test(addr == 160 && count == 1,"输入寄存器地址"); response = [4,2,0,1]; break;
                    case 5:
                        Test(addr == 0 && count is 0 or 65280, "单线圈命令");
                        coil = (ushort)(count == 0 ? 2 : 3); response = pdu; break;
                    case 6:
                        Test(addr == 120 && count == 65535, "FC06 整字");
                        word = (ushort)count; response = pdu; break;
                    case 22:
                        Test(addr == 120 && count == 0xfff7 && Read(pdu,5) is 0 or 8, "掩码写入");
                        word = (ushort)((word & count) | (Read(pdu,5) & ~count)); response = pdu; break;
                    default: throw new IOException("非预期写操作");
                }
                if (errorMode == 1) response = [(byte)(f+128),2];
                if (errorMode == 2) header[1]++;
                if (errorMode == 3) return;
                if (errorMode == 4) response = [f,3,0];
                if (errorMode == 5 && f == 5) response = [5,0,0,0,1];
                if (errorMode == 6 && f == 6) response = [6,0,120,0,0];
                if (errorMode == 7) header[6]++;
                if (errorMode == 8 && written && f == 3) response = [3,2,0,0];
                Put(header,4,(ushort)(1+response.Length));
                await stream.WriteAsync(header.AsMemory(0,3),token);
                await stream.WriteAsync(header.AsMemory(3),token);
                await stream.WriteAsync(response,token);
                if ((errorMode is 5 or 6) && (f is 1 or 3)) continue;
                if (errorMode == 8 && (!written || f != 3))
                {
                    written |= f == 6;
                    continue;
                }
                if (errorMode != 0) return;
            }
        }
        var server = Serve();
        using (var io = new ModbusIo(map))
        {
            await io.ConnectAsync(token);
            var s = await io.ReadAsync(token);
            Test(s[points[0]] == 0 && s[points[1]] == 1 && s[points[2]] == 1 && s[points[3]] == 0 &&
                s[points[4]] == 1 && s[points[5]] == 1 && s[points[6]] == word && s[points[7]] == 1, "四区解码");
            Test(requests.SequenceEqual(new byte[]{1,2,3,4}),"批量连续读取");
            foreach (int i in new[]{1,2,4,5,7})
            {
                bool blocked = false;
                try { await io.WriteAsync(points[i],1,token,0); } catch (InvalidOperationException) { blocked = true; }
                Test(blocked && requests.Count==4, "禁止写入");
            }
            bool stale = false;
            try { await io.WriteAsync(points[0], 0, token, expected: 1); }
            catch (OutputCancelled) { stale = true; }
            Test(stale && requests.Count == 5 && requests[^1] == 1, "确认后点位已变化，禁止写入");
            foreach(bool on in new[]{true,false})
            {
                await io.WriteAsync(points[0],Convert.ToUInt16(on),token,Convert.ToUInt16(!on));
                await io.WriteAsync(points[3],Convert.ToUInt16(on),token,Convert.ToUInt16(!on));
                Test(coil==(on?3:2) && word==(on?0xA55A:0xA552), "其他位未受影响");
            }
            await io.WriteAsync(points[6], 65535, token, 0xA552);
            Test(word == 65535 && requests.TakeLast(3).SequenceEqual(new byte[] { 3,6,3 }), "整字写入、预读和回读");
        }
        await server;
        for (errorMode = 1; errorMode <= 8; errorMode++)
        {
            word = 0xA552;
            requests.Clear();
            server = Serve();
            using var io = new ModbusIo(map);
            await io.ConnectAsync(token);
            bool rejected = false;
            try
            {
                if (errorMode == 5) await io.WriteAsync(points[0],1,token,0);
                else if (errorMode is 6 or 8) await io.WriteAsync(points[6],65535,token,0xA552);
                else await io.ReadAsync(token);
            }
            catch (IOException) { rejected = true; }
            Test(rejected, "未拒绝异常回执 " + errorMode);
            await server;
            if (errorMode == 5) Test(requests.SequenceEqual(new byte[] { 1,5 }), "线圈回执异常时不得重发");
            if (errorMode == 6) Test(requests.SequenceEqual(new byte[] { 3,6 }), "整字回执异常时不得重发");
            if (errorMode == 8) Test(requests.SequenceEqual(new byte[] { 3,6,3 }), "回读不符时不得重发");
        }
        return (true,"本机 TCP 四区读取、分段、权限、FC05、FC06、FC22、回读、邻位及异常回执通过");
    }
}
