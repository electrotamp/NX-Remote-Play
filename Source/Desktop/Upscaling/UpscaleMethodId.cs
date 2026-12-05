namespace NxRemotePlay.Client.Upscaling
{
    // The numbers are stored in options.json: never renumber, only add.
    public enum UpscaleMethodId
    {
        Off = 0,
        Auto = 1,
        Lanczos = 2,
        Fsr1 = 3,
        Sgsr1 = 4,
        Nis = 5,
        Anime4kFast = 6,
        Anime4kBalanced = 7,
        Anime4kQuality = 8,
        NeuralAnimeVideo = 9,
        NeuralNomosUni = 10,
        NeuralHfa2kAvc = 11,
        NeuralFast = 12,
        NeuralBalanced = 13,
        NeuralGameFast = 14,
        NeuralGameBalanced = 15,
        RtxVideo = 16,
        NeuralGameLite = 17,
        NeuralGameTiny = 18,
        NeuralGame12x4 = 19,
        NeuralGame20x6 = 20,
        NeuralGame28x7 = 21,
        NeuralGame40x8 = 22,
        NeuralGame56x10 = 23,
        NeuralGameAuto = 24,
    }
}
