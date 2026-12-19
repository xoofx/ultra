# Ultra.Core

Ultra is a an advanced profiler for .NET Applications available on Windows.

Ultra.Core is the core library that contains the core functionalities of the Ultra profiler:

- ETW sampling profiler via the class `EtwUltraProfiler`
- Set `UltraProfilerOptions.Cuda` when launching a Windows or Linux application to include CUDA kernels and memory copies from NVIDIA Nsight Systems in its Firefox profile. CUDA report failures preserve the target's CPU profile. When keeping trace files, pass the matching `.cuda.jsonl` file with the ETL or Linux perf trace to restore GPU tracks during conversion.
- Converter to Firefox Profiler format via the class `EtwConverterToFirefox`

## 📖 User Guide

For more details on how to use Ultra, please visit the [user guide](https://github.com/xoofx/Ultra/blob/main/doc/readme.md).

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause). 

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).
