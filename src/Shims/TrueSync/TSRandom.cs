using System;

namespace TrueSync
{
    public sealed class TSRandom
    {
        private const int N = 624;
        private const int M = 397;
        private const uint MATRIX_A = 0x9908B0DFu;
        private const uint UPPER_MASK = 0x80000000u;
        private const uint LOWER_MASK = 0x7FFFFFFFu;
        private const int MAX_RAND_INT = 0x7FFFFFFF;

        public static TSRandom instance;
        public static int? ForcedSeed;
        public static int encryptionKey;
        private static bool _creatEncryptionKey;

        private readonly uint[] mag01 = { 0u, MATRIX_A };
        private readonly uint[] mt = new uint[N];
        private int mti = N + 1;

        public static void Init() => instance = New(ForcedSeed ?? 1);

        public static TSRandom New(int seed)
        {
            var r = new TSRandom();
            r.init_genrand((uint)(ForcedSeed ?? seed));
            return r;
        }

        private void init_genrand(uint s)
        {
            mt[0] = s;
            for (mti = 1; mti < N; mti++)
                mt[mti] = 1812433253u * (mt[mti - 1] ^ (mt[mti - 1] >> 30)) + (uint)mti;
        }

        private uint genrand_int32()
        {
            uint y;
            if (mti >= N)
            {
                int kk;
                if (mti == N + 1)
                    init_genrand(5489u);
                for (kk = 0; kk < N - M; kk++)
                {
                    y = (mt[kk] & UPPER_MASK) | (mt[kk + 1] & LOWER_MASK);
                    mt[kk] = mt[kk + M] ^ (y >> 1) ^ mag01[y & 1u];
                }
                for (; kk < N - 1; kk++)
                {
                    y = (mt[kk] & UPPER_MASK) | (mt[kk + 1] & LOWER_MASK);
                    mt[kk] = mt[kk + (M - N)] ^ (y >> 1) ^ mag01[y & 1u];
                }
                y = (mt[N - 1] & UPPER_MASK) | (mt[0] & LOWER_MASK);
                mt[N - 1] = mt[M - 1] ^ (y >> 1) ^ mag01[y & 1u];
                mti = 0;
            }
            y = mt[mti++];
            y ^= y >> 11;
            y ^= (y << 7) & 0x9D2C5680u;
            y ^= (y << 15) & 0xEFC60000u;
            y ^= y >> 18;
            return y;
        }

        public int Next() => (int)(genrand_int32() >> 1);

        public static int CallNext()
        {
            if (instance == null) Init();
            return instance.Next();
        }

        public int Next(int minValue, int maxValue)
        {
            if (minValue > maxValue) (minValue, maxValue) = (maxValue, minValue);
            if (minValue == maxValue) return minValue;
            return minValue + (int)((long)Next() % (maxValue - minValue));
        }

        public FP NextFP() => (FP)Next() / (FP)MAX_RAND_INT;

        public FP Next(FP minValue, FP maxValue)
        {
            int minI = (int)(long)(minValue * (FP)1000);
            int maxI = (int)(long)(maxValue * (FP)1000);
            if (minI > maxI) (minI, maxI) = (maxI, minI);
            return FP.Floor((FP)(maxI - minI + 1) * NextFP() + (FP)minI) / (FP)1000;
        }

        public static int Range(int minValue, int maxValue)
        {
            if (instance == null) Init();
            return instance.Next(minValue, maxValue);
        }

        public static FP Range(FP minValue, FP maxValue)
        {
            if (instance == null) Init();
            return instance.Next(minValue, maxValue);
        }

        public static FP value
        {
            get
            {
                if (instance == null) Init();
                return instance.NextFP();
            }
        }

        public static TSVector onUnitSphere
        {
            get
            {
                FP u = value;
                FP v = value;
                FP theta = (FP)2 * TSMath.Pi * u;
                FP phi = TSMath.Acos((FP)2 * v - FP.One);
                FP sp = TSMath.Sin(phi);
                return new TSVector(sp * TSMath.Cos(theta), sp * TSMath.Sin(theta), TSMath.Cos(phi));
            }
        }

        public static void GenerateEncryptionKey()
        {
            _creatEncryptionKey = true;
            byte[] b = new byte[6];
            new System.Random().NextBytes(b);
            encryptionKey = (int)BitConverter.ToUInt32(b, 0);
        }
    }
}
